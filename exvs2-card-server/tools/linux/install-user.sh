#!/usr/bin/env bash
# [2026-11-27 plan §8] Installs the EXVS2 Client for the current user (no root, no sudo):
#   files → ~/.local/share/exvs2-client (0700), unit → ~/.config/systemd/user/exvs2-client.service
# Run from the unpacked exvs2-client-linux-*/ folder:  ./install-user.sh [--service]
set -euo pipefail
[ "$(id -u)" = 0 ] && { echo "Run this as your normal user, not root." >&2; exit 1; }
SRC="$(cd "$(dirname "$0")" && pwd)"
DST="${XDG_DATA_HOME:-$HOME/.local/share}/exvs2-client"
umask 077
mkdir -p "$DST"; chmod 700 "$DST"
for f in exvs2-client exvs2-card-server exvs2-card-server.runtimeconfig.json GAME-TABLES-NOTICE.txt cardserver.example.json README-CLIENT.md FILES.sha256; do
  [ -f "$SRC/$f" ] && install -m 0600 "$SRC/$f" "$DST/$f"
done
chmod 700 "$DST/exvs2-client" "$DST/exvs2-card-server" 2>/dev/null || true
[ -d "$SRC/hook" ] && { mkdir -p "$DST/hook"; cp -r "$SRC/hook/." "$DST/hook/"; }
if [ -f "$SRC/FILES.sha256" ]; then (cd "$DST" && sha256sum --quiet -c FILES.sha256 --ignore-missing) || { echo "File check failed: re-download the release." >&2; exit 1; }; fi
echo "Installed to $DST"
if [ "${1:-}" = "--service" ]; then
  U="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"; mkdir -p "$U"
  install -m 0644 "$SRC/exvs2-client.service" "$U/exvs2-client.service"
  systemctl --user daemon-reload
  echo "Service installed. Start it with: systemctl --user enable --now exvs2-client"
fi
