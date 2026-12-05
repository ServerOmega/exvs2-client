#!/usr/bin/env bash
# Build native/linux/exvs2reuse/exvs2reuse.c into libexvs2reuse.so for one runtime id.
# Usage: tools/linux/build-shim.sh <linux-x64|linux-arm64> <output .so>
# Exit 0 = built, 3 = no compiler for that architecture (the Client then builds it on the player's PC when it first
# starts a cab, if cc is installed). Contains no game data.
set -euo pipefail
RID="${1:?runtime id}"; OUT="${2:?output file}"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
SRC="$ROOT/native/linux/exvs2reuse/exvs2reuse.c"
case "$RID" in
  linux-x64)   CCS=(gcc cc x86_64-linux-gnu-gcc) ;;
  linux-arm64) CCS=(aarch64-linux-gnu-gcc) ;;
  *) echo "unknown runtime id $RID" >&2; exit 2 ;;
esac
for CC in "${CCS[@]}"; do
  command -v "$CC" >/dev/null 2>&1 || continue
  # a plain gcc/cc builds for the machine it runs on: only use it for the matching architecture
  if [ "$RID" = linux-x64 ] && [ "$(uname -m)" != x86_64 ] && [ "$CC" != x86_64-linux-gnu-gcc ]; then continue; fi
  mkdir -p "$(dirname "$OUT")"
  "$CC" -shared -fPIC -O2 -Wall -o "$OUT" "$SRC" -ldl
  chmod 755 "$OUT"
  exit 0
done
echo "no compiler for $RID: the Client will build the shim on first cab start if cc is installed" >&2
exit 3
