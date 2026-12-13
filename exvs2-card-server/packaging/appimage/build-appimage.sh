#!/usr/bin/env bash
# Build a self-contained linux-x64 EXVS2 Client AppImage.
# No sudo required. Run from anywhere:
#   packaging/appimage/build-appimage.sh
# Optional: VERSION=1.2.3  OUT=/path/to/dir  (defaults: Directory.Build.props + artifacts/appimage)  BUNDLE_ELECTRON=0  BUNDLE_WEBKIT=1
#
# Bundles the official compiled hook DLL via packaging/bundle-hook.sh (HOOK_DLL or packaging/hook-input/,
# SHA-256 checked) and the Client window (Electron, see packaging/linux/electron; BUNDLE_ELECTRON=0 skips it).
# [2026-12-12] WebKitGTK is no longer bundled by default (BUNDLE_WEBKIT=1 still adds it, see webkit/).
# Never bundles hook source, the game exe, AMD fix DLLs, arcade key files, secrets, or server addresses.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
PACK="$(cd "$(dirname "$0")" && pwd)"
RID="${RID:-linux-x64}"
# appimagetool 1.9.1 (versioned release, not the rolling "continuous" tag) and type2-runtime 20251108.
APPIMAGETOOL_VER="1.9.1"
APPIMAGETOOL_URL="https://github.com/AppImage/appimagetool/releases/download/${APPIMAGETOOL_VER}/appimagetool-x86_64.AppImage"
APPIMAGETOOL_SHA256="ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0"
RUNTIME_VER="20251108"
RUNTIME_URL="https://github.com/AppImage/type2-runtime/releases/download/${RUNTIME_VER}/runtime-x86_64"
RUNTIME_SHA256="2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d"

if [[ "$RID" != linux-x64 ]]; then
  echo "This script currently packs only linux-x64 (RID=$RID)." >&2
  exit 64
fi

VERSION="${VERSION:-}"
if [ -z "$VERSION" ]; then
  VERSION="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$ROOT/Directory.Build.props" | head -1)"
  VERSION="${VERSION:-0.0.0}"
  if command -v git >/dev/null && git -C "$ROOT" rev-parse --short HEAD >/dev/null 2>&1; then
    VERSION="$VERSION+$(git -C "$ROOT" rev-parse --short HEAD)"
  fi
fi
OUT="${OUT:-$ROOT/artifacts/appimage}"
CACHE="${XDG_CACHE_HOME:-$HOME/.cache}/exvs2-client-build"
APPDIR="$OUT/AppDir"
mkdir -p "$OUT" "$CACHE"

# --- safety: never copy these into the AppDir ---
should_skip() {
  local r="$1"
  case "$r" in
    hook|hook/*|previous|previous/*) return 0 ;;
  esac
  local b
  b="$(basename "$r")"
  case "$b" in
    XINPUT9_1_0.dll|*.exvs2patch.json|tag.secret|*.secret|*.pem|*.key|*.pfx|*.p12|.env|.env.*|cardserver.json|cardserver.db|cardserver.db-*) return 0 ;;
    vsac*_Release.exe|vsac*.exe|amu.exe|eacnet*|*d3d9.dll|*d3d11.dll|*dxgi.dll|d3dcompiler*.dll|nvapi*.dll) return 0 ;;
  esac
  return 1
}

echo "Publishing EXVS2 Client $VERSION ($RID, self-contained single file)…"
PUB="$OUT/publish"
rm -rf "$PUB" "$APPDIR"
mkdir -p "$PUB"
for P in src/Exvs2.Client src/Exvs2.CardServer; do
  dotnet publish "$ROOT/$P" -c Release -r "$RID" --self-contained \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=false \
    -p:Version="${VERSION%%+*}" -p:InformationalVersion="$VERSION" \
    -p:DebugType=embedded ${SHIPPED_HOOK_DLL:+"-p:ShippedHookDll=$SHIPPED_HOOK_DLL"} --nologo -o "$PUB"
done

# AppDir layout
mkdir -p "$APPDIR/usr/bin/native" \
  "$APPDIR/usr/share/applications" \
  "$APPDIR/usr/share/icons/hicolor/256x256/apps" \
  "$APPDIR/usr/share/licenses/exvs2-client" \
  "$APPDIR/usr/share/exvs2-client/fonts"
install -m 0755 "$PACK/AppRun" "$APPDIR/AppRun"
install -m 0644 "$ROOT/packaging/shared/exvs2-client.desktop" "$APPDIR/exvs2-client.desktop"
install -m 0644 "$ROOT/packaging/shared/exvs2-client.desktop" "$APPDIR/usr/share/applications/exvs2-client.desktop"
install -m 0644 "$ROOT/packaging/shared/exvs2-client.png" "$APPDIR/exvs2-client.png"
install -m 0644 "$ROOT/packaging/shared/exvs2-client.png" "$APPDIR/usr/share/icons/hicolor/256x256/apps/exvs2-client.png"

for F in exvs2-client exvs2-card-server; do
  if [ -f "$PUB/$F" ]; then
    install -m 0755 "$PUB/$F" "$APPDIR/usr/bin/$F"
  fi
done
# card-server may emit a leftover runtimeconfig next to a single-file build; keep it if present.
[ -f "$PUB/exvs2-card-server.runtimeconfig.json" ] && install -m 0644 "$PUB/exvs2-card-server.runtimeconfig.json" "$APPDIR/usr/bin/"

# Socket shim (SO_REUSEADDR). Source is in-tree; not a game or hook file.
if [ -x "$ROOT/tools/linux/build-shim.sh" ]; then
  "$ROOT/tools/linux/build-shim.sh" "$RID" "$APPDIR/usr/bin/native/libexvs2reuse.so" || {
    echo "warning: libexvs2reuse.so was not built (need gcc). The Client can compile it later into the data dir." >&2
  }
fi

# Licenses: GPL-3.0 for the Client, OFL for the bundled M PLUS 1p (and other UI) fonts.
# The web UI and fonts are also embedded in the binary; these copies are for the package.
install -m 0644 "$ROOT/LICENSE" "$APPDIR/usr/share/licenses/exvs2-client/LICENSE"
install -m 0644 "$ROOT/src/Exvs2.CardServer/Web/wwwroot/fonts/OFL.txt" "$APPDIR/usr/share/licenses/exvs2-client/OFL-MPLUS1p.txt"
[ -f "$ROOT/src/Exvs2.CardServer/Web/wwwroot/fonts/OFL-skins.txt" ] && \
  install -m 0644 "$ROOT/src/Exvs2.CardServer/Web/wwwroot/fonts/OFL-skins.txt" "$APPDIR/usr/share/licenses/exvs2-client/OFL-skins.txt"
[ -f "$ROOT/src/Exvs2.CardServer/Web/wwwroot/fonts/cjk/OFL-Noto.txt" ] && \
  install -m 0644 "$ROOT/src/Exvs2.CardServer/Web/wwwroot/fonts/cjk/OFL-Noto.txt" "$APPDIR/usr/share/licenses/exvs2-client/OFL-Noto.txt"
[ -f "$ROOT/notices/GAME-TABLES-NOTICE.txt" ] && \
  install -m 0644 "$ROOT/notices/GAME-TABLES-NOTICE.txt" "$APPDIR/usr/share/licenses/exvs2-client/GAME-TABLES-NOTICE.txt"
# Offline M PLUS 1p font files (OFL) — also embedded in the Client for the web UI.
for f in "$ROOT/src/Exvs2.CardServer/Web/wwwroot/fonts"/MPLUS1p-*.woff2 "$ROOT/src/Exvs2.CardServer/Web/wwwroot/fonts/OFL.txt"; do
  [ -f "$f" ] && install -m 0644 "$f" "$APPDIR/usr/share/exvs2-client/fonts/"
done
[ -f "$ROOT/config/cardserver.example.json" ] && install -m 0644 "$ROOT/config/cardserver.example.json" "$APPDIR/usr/share/exvs2-client/cardserver.example.json"

# [2026-12-12] The Client window: a pinned Electron (SHA-256 checked) + packaging/linux/electron, in usr/lib/exvs2-electron.
# The Client finds it through $APPDIR; nothing is put on PATH or LD_LIBRARY_PATH. BUNDLE_ELECTRON=0 builds without it
# (the Client then uses the PC's WebKitGTK, a browser window or a tab, as before).
if [ "${BUNDLE_ELECTRON:-1}" = 0 ]; then
  echo "BUNDLE_ELECTRON=0: building without the Client window (Electron)." >&2
else
  CACHE="$CACHE" "$ROOT/packaging/linux/electron/bundle-electron.sh" "$APPDIR/usr/lib/exvs2-electron" --rid "$RID"
fi

# Final sweep: refuse if a forbidden file slipped in (before the official hook is copied in).
while IFS= read -r -d '' f; do
  rel="${f#"$APPDIR"/}"
  if should_skip "$rel"; then
    echo "refusing: $rel must not be bundled in the AppImage" >&2
    exit 65
  fi
done < <(find "$APPDIR" -type f -print0)

# Official compiled hook only (fails if the DLL or expected SHA-256 is missing).
"$ROOT/packaging/bundle-hook.sh" "$APPDIR/usr/bin"

# WebKitGTK for the Client's own window (Debian 12 packages from webkit/webkit-bundle.lock, SHA-256 checked, RPATH-patched,
# nothing on LD_LIBRARY_PATH). The Client uses the PC's own WebKitGTK when it has one and this copy only when it has none.
# Needs python3 and network access to snapshot.debian.org on the first build (cached in $CACHE/webkit-debs afterwards);
# patchelf is used from PATH, or installed with pip into $CACHE. Never bundles glibc, libstdc++, GPU drivers or Mesa.
# BUNDLE_WEBKIT=0 builds the small AppImage without it (the Client then falls back to a browser window as before).
# [2026-12-12] Off by default now that the Client window is Electron (about 50 MB saved); BUNDLE_WEBKIT=1 adds it back.
if [ "${BUNDLE_WEBKIT:-0}" = 0 ]; then
  echo "WebKitGTK is not bundled (the Client window is Electron; BUNDLE_WEBKIT=1 adds it)." >&2
else
  command -v python3 >/dev/null || { echo "python3 is needed to bundle WebKitGTK (or set BUNDLE_WEBKIT=0)." >&2; exit 66; }
  python3 "$PACK/webkit/bundle-webkit.py" "$APPDIR" --cache "$CACHE"
fi

fetch() {
  local url="$1" dest="$2" sha="$3"
  if [ -f "$dest" ] && echo "$sha  $dest" | sha256sum -c --status; then
    return 0
  fi
  echo "Downloading $(basename "$dest")…"
  curl -fsSL -o "$dest.part" "$url"
  echo "$sha  $dest.part" | sha256sum -c
  mv "$dest.part" "$dest"
  chmod +x "$dest"
}

TOOL="$CACHE/appimagetool-x86_64-${APPIMAGETOOL_VER}.AppImage"
RT="$CACHE/runtime-x86_64-${RUNTIME_VER}"
fetch "$APPIMAGETOOL_URL" "$TOOL" "$APPIMAGETOOL_SHA256"
fetch "$RUNTIME_URL" "$RT" "$RUNTIME_SHA256"

# Update information (zsync) is left off on purpose: there is no public AppImage feed yet.
# To enable later, pass e.g.:
#   UPDATE_INFO='gh-releases-zsync|ServerOmega|exvs2-card-server|latest|EXVS2_Client-*-x86_64.AppImage.zsync'
#   and add  --updateinformation "$UPDATE_INFO"  below (never commit a live URL until that feed exists).
SAFE_VER="${VERSION//+/-}"
NAME="EXVS2_Client-${SAFE_VER}-x86_64.AppImage"
ARCH=x86_64
export ARCH VERSION
# appimagetool may need FUSE; --appimage-extract-and-run works without it.
TOOL_RUN=("$TOOL")
if ! "$TOOL" --version >/dev/null 2>&1; then
  TOOL_RUN=("$TOOL" --appimage-extract-and-run)
fi
"${TOOL_RUN[@]}" --runtime-file "$RT" "$APPDIR" "$OUT/$NAME"
chmod +x "$OUT/$NAME"
echo
echo "Built $OUT/$NAME"
echo "Run (no sudo):  $OUT/$NAME"
echo "Config: ~/.config/exvs2-client    Data: ~/.local/share/exvs2-client/data"
