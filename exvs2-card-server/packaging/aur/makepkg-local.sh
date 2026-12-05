#!/usr/bin/env bash
# Build the exvs2-client Arch package from this checkout (no git download, no push).
# Usage (CachyOS / Arch, as your normal user):
#   packaging/aur/makepkg-local.sh           # build the .pkg.tar.zst in packaging/aur/
#   packaging/aur/makepkg-local.sh -si       # also install; -i needs sudo
# Building does not need sudo. Installing with makepkg -i does.
set -euo pipefail
[ "$(id -u)" = 0 ] && { echo "Don't run this as root. makepkg must be a normal user; only the install step uses sudo." >&2; exit 1; }
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
AUR="$(cd "$(dirname "$0")" && pwd)"
export EXVS2_SRC="$ROOT"
export PKGDEST="${PKGDEST:-$AUR}"
export SRCDEST="${SRCDEST:-$AUR/.srcdest}"
export BUILDDIR="${BUILDDIR:-$AUR/.build}"
mkdir -p "$PKGDEST" "$SRCDEST" "$BUILDDIR"
cd "$AUR"
# Forward any makepkg flags (default: -f to rebuild).
if [ "$#" -eq 0 ]; then
  exec makepkg -f
else
  exec makepkg "$@"
fi
