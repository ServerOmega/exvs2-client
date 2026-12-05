#!/usr/bin/env bash
# Copy the official compiled hook DLL into a package or release directory.
# The DLL and its source are never committed; this script is the only path that
# places hook/XINPUT9_1_0.dll next to the Client binaries.
#
# Usage:
#   packaging/bundle-hook.sh DEST_DIR
#
# Inputs (first match wins for the DLL and for the expected hash):
#   HOOK_DLL          path to XINPUT9_1_0.dll
#   packaging/hook-input/XINPUT9_1_0.dll
#   HOOK_DLL_SHA256   expected SHA-256 (64 hex chars)
#   packaging/hook-input/SHA256
#   ExeFingerprints.CurrentHookDllSha256 (default when neither is set)
# RELEASE_HOOK_STRICT=1 refuses any hook other than ExeFingerprints.CurrentHookDllSha256.
# Optional: HOOK_VERSION or packaging/hook-input/VERSION.txt  (written as hook/VERSION.txt)
#
# Fails if the DLL or the expected hash is missing, or if the hash does not match.
# Still never copies the game exe, AMD/DirectX fix DLLs, arcade keys, or secrets.
set -euo pipefail

if [ "$#" -lt 1 ] || [ -z "${1:-}" ]; then
  echo "usage: $0 DEST_DIR" >&2
  exit 64
fi

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DEST="$(mkdir -p "$1" && cd "$1" && pwd)"
INPUT="$ROOT/packaging/hook-input"
DLL="${HOOK_DLL:-}"
if [ -z "$DLL" ] && [ -f "$INPUT/XINPUT9_1_0.dll" ]; then
  DLL="$INPUT/XINPUT9_1_0.dll"
fi
if [ -z "$DLL" ] || [ ! -f "$DLL" ]; then
  echo "refusing: no official hook DLL. Set HOOK_DLL=/path/to/XINPUT9_1_0.dll or place that file in packaging/hook-input/ (gitignored). See packaging/hook-input/README.md." >&2
  exit 65
fi

# Refuse obvious non-hook payloads by name only; the SHA-256 check is the real gate.
base="$(basename "$DLL")"
if [ "$base" != "XINPUT9_1_0.dll" ]; then
  echo "refusing: hook input must be named XINPUT9_1_0.dll (got $base)." >&2
  exit 65
fi

EXPECT="${HOOK_DLL_SHA256:-}"
if [ -z "$EXPECT" ] && [ -f "$INPUT/SHA256" ]; then
  EXPECT="$(tr -d '[:space:]' < "$INPUT/SHA256")"
  EXPECT="${EXPECT%% *}"
fi
# [2026-12-04 0.1.0-pre.1] The hook the Client trusts online (ExeFingerprints.CurrentHookDllSha256). It is the default
# expected hash; with RELEASE_HOOK_STRICT=1 (make-release.sh) any other hash is refused, so a release never bundles a hook
# its own Client would block online.
CURRENT="$(sed -n 's/.*CurrentHookDllSha256 = "\([0-9a-f]\{64\}\)".*/\1/p' "$ROOT/src/Exvs2.CardServer.Local/GameFiles/ExeFingerprints.cs" | head -n 1)"
[ -z "$EXPECT" ] && EXPECT="$CURRENT"
EXPECT="$(printf '%s' "$EXPECT" | tr 'A-F' 'a-f')"
if [ "${RELEASE_HOOK_STRICT:-0}" = 1 ] && [ "$EXPECT" != "$CURRENT" ]; then
  echo "refusing: the expected hook SHA-256 ($EXPECT) is not the hook this Client trusts online ($CURRENT). Update ExeFingerprints.CurrentHookDllSha256 first." >&2
  exit 65
fi
if [ -z "$EXPECT" ]; then
  echo "refusing: no expected hook SHA-256. Set HOOK_DLL_SHA256 or put the 64-character hex hash in packaging/hook-input/SHA256." >&2
  exit 65
fi
if ! printf '%s' "$EXPECT" | grep -Eq '^[0-9a-f]{64}$'; then
  echo "refusing: HOOK_DLL_SHA256 / hook-input/SHA256 must be a 64-character hex SHA-256." >&2
  exit 65
fi

GOT="$(sha256sum -b "$DLL" | awk '{print $1}')"
if [ "$GOT" != "$EXPECT" ]; then
  echo "refusing: hook DLL SHA-256 is $GOT, expected $EXPECT." >&2
  exit 65
fi

mkdir -p "$DEST/hook"
# Copy only; never move or delete the operator's input file.
cp -f "$DLL" "$DEST/hook/XINPUT9_1_0.dll"
printf '%s\n' "$GOT" > "$DEST/hook/SHA256"
VER="${HOOK_VERSION:-}"
if [ -z "$VER" ] && [ -f "$INPUT/VERSION.txt" ]; then
  VER="$(tr -d '\r' < "$INPUT/VERSION.txt" | head -n 1)"
fi
if [ -n "$VER" ]; then
  printf '%s\n' "$VER" > "$DEST/hook/VERSION.txt"
fi
echo "Bundled official hook DLL into $DEST/hook/XINPUT9_1_0.dll (SHA-256 $GOT)."
