#!/usr/bin/env bash
# Put the EXVS2 Client window (a pinned Electron build plus packaging/linux/electron/main.js) into DEST:
#   packaging/linux/electron/bundle-electron.sh DEST [--rid linux-x64|linux-arm64]
# DEST becomes e.g. AppDir/usr/lib/exvs2-electron with the executable exvs2-client-window and resources/app/.
# The Electron zip comes from the official GitHub release, SHA-256 checked, cached in $CACHE.
# Nothing else is downloaded; no npm packages are used (the window has no dependencies).
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../../.." && pwd)"
DEST="${1:-}"; shift || true
RID="linux-x64"
while [ $# -gt 0 ]; do
  case "$1" in
    --rid) RID="$2"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 64 ;;
  esac
done
[ -n "$DEST" ] || { echo "usage: $0 DEST [--rid linux-x64|linux-arm64]" >&2; exit 64; }

ELECTRON_VER="45.7.0"
case "$RID" in
  linux-x64)   EARCH=x64;   ESHA="12d485d751fd7b301898d7186704f8826e639d9d246be12edc7f3bb0090e768d" ;;
  linux-arm64) EARCH=arm64; ESHA="34f0aa414768e9703a00dc64fcd9e318ed4a65fa182e4ccac5e6b2e86c1121a8" ;;
  *) echo "Electron isn't bundled for $RID." >&2; exit 64 ;;
esac
ZIP="electron-v${ELECTRON_VER}-linux-${EARCH}.zip"
URL="https://github.com/electron/electron/releases/download/v${ELECTRON_VER}/${ZIP}"
CACHE="${CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/exvs2-client-build}"
mkdir -p "$CACHE"

if ! { [ -f "$CACHE/$ZIP" ] && echo "$ESHA  $CACHE/$ZIP" | sha256sum -c --status; }; then
  echo "Downloading $ZIP…"
  curl -fsSL -o "$CACHE/$ZIP.part" "$URL"
  echo "$ESHA  $CACHE/$ZIP.part" | sha256sum -c
  mv "$CACHE/$ZIP.part" "$CACHE/$ZIP"
fi
command -v unzip >/dev/null || { echo "unzip is needed to bundle the Client window." >&2; exit 66; }

rm -rf "$DEST"
mkdir -p "$DEST"
unzip -q "$CACHE/$ZIP" -d "$DEST"
mv "$DEST/electron" "$DEST/exvs2-client-window"
# Electron's own demo app is never needed; our app folder takes its place.
rm -f "$DEST/resources/default_app.asar"
# The setuid sandbox helper can't work from an AppImage or a user folder (it would need root); Chromium uses its
# user-namespace sandbox instead, and the Client passes --no-sandbox only where the distro turned that off.
rm -f "$DEST/chrome-sandbox"
# Chromium's own UI strings (context menu, dialogs): keep the languages the web UI speaks, drop the rest (about 40 MB).
if [ -d "$DEST/locales" ]; then
  find "$DEST/locales" -name '*.pak' ! -name 'en-US.pak' ! -name 'ja.pak' ! -name 'zh-TW.pak' ! -name 'zh-CN.pak' \
    ! -name 'ko.pak' ! -name 'fr.pak' ! -name 'es.pak' ! -name 'es-419.pak' -delete
fi
mkdir -p "$DEST/resources/app"
install -m 0644 "$HERE/package.json" "$HERE/main.js" "$DEST/resources/app/"
install -m 0644 "$ROOT/packaging/shared/exvs2-client.png" "$DEST/resources/app/icon.png"
chmod 0755 "$DEST/exvs2-client-window"
[ -f "$DEST/chrome_crashpad_handler" ] && chmod 0755 "$DEST/chrome_crashpad_handler"
printf 'electron %s\nrid %s\nsha256 %s\n' "$ELECTRON_VER" "$RID" "$ESHA" > "$DEST/BUNDLE.txt"
echo "Client window (Electron $ELECTRON_VER, $RID) in $DEST ($(du -sh "$DEST" | cut -f1))."
