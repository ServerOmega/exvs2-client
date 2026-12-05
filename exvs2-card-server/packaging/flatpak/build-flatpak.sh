#!/usr/bin/env bash
# Build and (optionally) install the EXVS2 Client Flatpak for the current user. No sudo.
#
#   packaging/flatpak/build-flatpak.sh            # build only
#   packaging/flatpak/build-flatpak.sh --install  # build and flatpak --user install
#   packaging/flatpak/build-flatpak.sh --repo DIR --gpg KEYID
#       # primary update path: a self-hosted signed ostree repo + .flatpakref
#
# Prerequisites on CachyOS: flatpak, flatpak-builder, and the 24.08 runtime + SDK +
# org.freedesktop.Sdk.Extension.dotnet8 (the script will install those for the user if missing).
set -euo pipefail
[ "$(id -u)" = 0 ] && { echo "Don't run this as root. Use flatpak --user (no sudo)." >&2; exit 1; }

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
MANIFEST="$ROOT/packaging/flatpak/org.serveromega.Exvs2Client.yml"
APPID="org.serveromega.Exvs2Client"
RUNTIME_VER="24.08"
OUT="${OUT:-$ROOT/artifacts/flatpak}"
STATE="$OUT/.flatpak-builder"
BUILDDIR="$OUT/build"
INSTALL=0
REPO=""
GPG=""
while [ $# -gt 0 ]; do
  case "$1" in
    --install) INSTALL=1; shift ;;
    --repo) REPO="$2"; shift 2 ;;
    --gpg) GPG="$2"; shift 2 ;;
    *) echo "usage: $0 [--install] [--repo DIR] [--gpg KEYID]" >&2; exit 64 ;;
  esac
done
mkdir -p "$OUT"

need() { command -v "$1" >/dev/null || { echo "Install $1 first (pacman -S $1). No sudo is used by this script." >&2; exit 1; }; }
need flatpak
need flatpak-builder

install_runtime() {
  local r="$1"
  if ! flatpak info --user "$r" >/dev/null 2>&1 && ! flatpak info --system "$r" >/dev/null 2>&1; then
    echo "Installing $r for this user (Flathub)…"
    flatpak remote-add --user --if-not-exists flathub https://flathub.org/repo/flathub.flatpakrepo || true
    flatpak install --user -y flathub "$r"
  fi
}
install_runtime "org.freedesktop.Platform//$RUNTIME_VER"
install_runtime "org.freedesktop.Sdk//$RUNTIME_VER"
install_runtime "org.freedesktop.Sdk.Extension.dotnet8//$RUNTIME_VER"

EXTRA=()
if [ -n "$REPO" ]; then
  mkdir -p "$REPO"
  EXTRA+=(--repo="$REPO")
  [ -n "$GPG" ] && EXTRA+=(--gpg-sign="$GPG")
fi

# Fail early: the official compiled hook is required (the sandbox only sees the checkout).
if [ -n "${HOOK_DLL:-}" ] && [ -f "$HOOK_DLL" ]; then
  mkdir -p "$ROOT/packaging/hook-input"
  cp -f "$HOOK_DLL" "$ROOT/packaging/hook-input/XINPUT9_1_0.dll"
  if [ -n "${HOOK_DLL_SHA256:-}" ]; then
    printf '%s\n' "$HOOK_DLL_SHA256" > "$ROOT/packaging/hook-input/SHA256"
  fi
  if [ -n "${HOOK_VERSION:-}" ]; then
    printf '%s\n' "$HOOK_VERSION" > "$ROOT/packaging/hook-input/VERSION.txt"
  fi
fi
if [ ! -f "$ROOT/packaging/hook-input/XINPUT9_1_0.dll" ] || { [ -z "${HOOK_DLL_SHA256:-}" ] && [ ! -f "$ROOT/packaging/hook-input/SHA256" ]; }; then
  echo "refusing: stage the official hook first (HOOK_DLL + HOOK_DLL_SHA256, or packaging/hook-input/XINPUT9_1_0.dll and SHA256). See packaging/hook-input/README.md." >&2
  exit 65
fi

echo "Building $APPID…"
flatpak-builder --user --force-clean --state-dir="$STATE" "${EXTRA[@]}" "$BUILDDIR" "$MANIFEST"

if [ -n "$REPO" ]; then
  if [ -n "$GPG" ]; then
    flatpak build-update-repo --gpg-sign="$GPG" "$REPO"
  else
    flatpak build-update-repo "$REPO"
    echo "warning: repo is unsigned; pass --gpg KEYID for the primary signed-repo path." >&2
  fi
  REF="$OUT/$APPID.flatpakref"
  # File:// repo for a local test. Host the repo over https and change Url= for others.
  cat > "$REF" <<REF
[Flatpak Ref]
Name=$APPID
Title=EXVS2 Client
Url=file://$(readlink -f "$REPO")
Branch=master
IsRuntime=false
RuntimeRepo=https://flathub.org/repo/flathub.flatpakrepo
REF
  echo "Wrote $REF"
  echo "Add and install (user, no sudo):"
  echo "  flatpak --user remote-add --if-not-exists --no-gpg-verify exvs2-client file://$(readlink -f "$REPO")"
  echo "  # with --gpg, drop --no-gpg-verify and use the .flatpakref:"
  echo "  flatpak --user install --from $REF"
  echo "Update later:  flatpak update $APPID"
fi

if [ "$INSTALL" = 1 ]; then
  if [ -n "$REPO" ]; then
    flatpak --user remote-add --if-not-exists --no-gpg-verify exvs2-local "file://$(readlink -f "$REPO")"
    flatpak --user install -y exvs2-local "$APPID"
  else
    flatpak-builder --user --force-clean --state-dir="$STATE" --install "$BUILDDIR" "$MANIFEST"
  fi
  echo "Run:  flatpak run $APPID"
fi
