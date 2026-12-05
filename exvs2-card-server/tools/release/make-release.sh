#!/usr/bin/env bash
# Builds a signed, checksummed EXVS2 Client release for the update feed (docs/RELEASES.md).
#
#   tools/release/make-release.sh VERSION --key PATH/TO/release-key.pem [--out DIR] [--rids "win-x64 linux-x64 linux-arm64"]
#                                 [--no-update-feed] [--allow-test-key] [--skip-vuln-scan]
#
# [2026-12-04 0.1.0-pre.1] Release inputs (docs/RELEASE-KEY-WALKTHROUGH.md):
#   - public keys: config/release/release-public-keys.txt (or RELEASE_PUBLIC_KEYS="KEY1,KEY2"); refuses when there are none.
#   - update feed: config/release/update-feed.txt (or UPDATE_FEED_URL=https://...); refuses when blank unless --no-update-feed.
#   - stand-in LM: LMSTANDIN_DIR (default: ../exvs2-lm-standin next to this repo) must be at the pinned commit
#     (LmStandinPin in src/Exvs2.CardServer.Local/Exvs2.CardServer.Local.csproj) with no local changes.
#   - hook: packaging/bundle-hook.sh with RELEASE_HOOK_STRICT=1 (only ExeFingerprints.CurrentHookDllSha256).
#   - Linux: the SO_REUSEADDR shim must build for every Linux runtime in --rids (no silent skip). Without an arm64 cross
#     compiler, leave linux-arm64 out of --rids.
#
# [2026-11-27 plan §9.5-9.6] Before building: tools/security/nuget-audit.sh (refuses on any known vulnerable package,
# direct or transitive). Each package carries FILES.sha256 (every file's SHA-256; SHA256SUMS signs the archives).
# Optional Windows code signing: set EXVS2_CODESIGN_PFX (a .pfx outside the repo) and EXVS2_CODESIGN_PASS_FILE,
# with osslsigncode installed; the .exe files are then Authenticode-signed before packing. Unset = unsigned (as before).
#
# VERSION decides the channel: 0.2.0 = Stable (normal GitHub release), 0.2.0-beta.1 = Beta (GitHub pre-release).
# Output: exvs2-client-win-x64.zip, exvs2-client-linux-x64.tar.gz, exvs2-client-linux-arm64.tar.gz,
#         SHA256SUMS (sha256sum format) and SHA256SUMS.sig (ECDSA P-256 over the exact SHA256SUMS bytes).
# This script never talks to GitHub. It prints the `gh release create` command for you to run yourself.
set -euo pipefail

VERSION="${1:-}"; shift || true
KEY=""; OUT=""; ALLOW_TEST=0; SKIP_SCAN=0; NO_FEED=0; RIDS="win-x64 linux-x64 linux-arm64"
while [ $# -gt 0 ]; do
  case "$1" in
    --key) KEY="$2"; shift 2 ;;
    --out) OUT="$2"; shift 2 ;;
    --rids) RIDS="$2"; shift 2 ;;
    --no-update-feed) NO_FEED=1; shift ;;
    --allow-test-key) ALLOW_TEST=1; shift ;;
    --skip-vuln-scan) SKIP_SCAN=1; shift ;;
    *) echo "unknown option $1" >&2; exit 64 ;;
  esac
done
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || { echo "usage: $0 VERSION --key KEY.pem [--out DIR]  (VERSION like 0.2.0 or 0.2.0-beta.1)" >&2; exit 64; }
[ -n "$KEY" ] && [ -f "$KEY" ] || { echo "--key: the release private key file is required (see docs/RELEASES.md)" >&2; exit 64; }

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
OUT="${OUT:-$ROOT/artifacts/release-$VERSION}"
case "$(cd "$(dirname "$KEY")" && pwd)/" in "$ROOT"/*) echo "refusing: the private key is inside the repository. Keep it outside (docs/RELEASES.md)." >&2; exit 65 ;; esac
# [2026-11-24 security audit M4] release builds trust only the release public keys; the TEST key only with
# --allow-test-key (built with -p:UpdateTestKey=true, for a local test feed)
# [2026-12-04] the public keys and the feed are build input (config/release/), never typed into code
nonblank() { [ -f "$1" ] && tr -d '\r' < "$1" | sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//' | grep -v '^#' | grep -v '^$' || true; }
KEYS_LIST="${RELEASE_PUBLIC_KEYS:-$(nonblank "$ROOT/config/release/release-public-keys.txt" | paste -sd, -)}"
if grep -q -- '-----BEGIN' "$ROOT/config/release/release-public-keys.txt" 2>/dev/null; then
  echo "refusing: config/release/release-public-keys.txt contains a PRIVATE key. Remove it now; only public keys go there." >&2; exit 65
fi
if [ -z "$KEYS_LIST" ] && [ "$ALLOW_TEST" != 1 ]; then
  echo "refusing: no release public key. Add it to config/release/release-public-keys.txt first (docs/RELEASE-KEY-WALKTHROUGH.md)," >&2
  echo "or pass --allow-test-key for a local test feed only." >&2; exit 65
fi
FEED="${UPDATE_FEED_URL:-$(nonblank "$ROOT/config/release/update-feed.txt" | head -n 1)}"
if [ -z "$FEED" ] && [ "$NO_FEED" != 1 ]; then
  echo "refusing: no update feed in config/release/update-feed.txt, so players would never get updates." >&2
  echo "Add the https address (docs/RELEASE-KEY-WALKTHROUGH.md), or pass --no-update-feed for a build without auto-update." >&2; exit 65
fi
[ -z "$FEED" ] || [[ "$FEED" == https://* ]] || { echo "refusing: the update feed must be an https address." >&2; exit 65; }
LMSTANDIN_DIR="${LMSTANDIN_DIR:-$(cd "$ROOT/.." && pwd)/exvs2-lm-standin}"
PIN=$(sed -n 's/.*<LmStandinPin[^>]*>\([0-9a-f]\{7,40\}\)<.*/\1/p' "$ROOT/src/Exvs2.CardServer.Local/Exvs2.CardServer.Local.csproj" | head -n 1)
STANDIN_HEAD=$(git -C "$LMSTANDIN_DIR" rev-parse HEAD 2>/dev/null || true)
[[ -n "$PIN" && "$STANDIN_HEAD" == "$PIN"* ]] || { echo "refusing: the stand-in LM at $LMSTANDIN_DIR is at ${STANDIN_HEAD:-nothing}, not the pinned $PIN." >&2; exit 65; }
[ -z "$(git -C "$LMSTANDIN_DIR" status --porcelain --untracked-files=no)" ] || { echo "refusing: the stand-in LM checkout has local changes." >&2; exit 65; }
CLIENT_HEAD=$(git -C "$ROOT" rev-parse HEAD)
[ -z "$(git -C "$ROOT" status --porcelain --untracked-files=no)" ] || echo "warning: this repository has uncommitted changes; the release won't match commit $CLIENT_HEAD." >&2
RELPROPS=(-p:ReleasePublicKeys="$KEYS_LIST" -p:UpdateFeedUrl="$FEED" -p:LmStandinDir="$LMSTANDIN_DIR" -p:RequireLmStandinPin=true)
TESTKEY=""; [ "$ALLOW_TEST" = 1 ] && TESTKEY="-p:UpdateTestKey=true"
CHANNEL=Stable; PRE=""; [[ "$VERSION" == *-* ]] && { CHANNEL=Beta; PRE="--prerelease"; }

if [ "$SKIP_SCAN" != 1 ]; then
  "$ROOT/tools/security/nuget-audit.sh" || { echo "refusing: fix the vulnerable packages above first (or --skip-vuln-scan for a local test build)." >&2; exit 65; }
fi
SIGN=0
if [ -n "${EXVS2_CODESIGN_PFX:-}" ]; then
  command -v osslsigncode >/dev/null || { echo "EXVS2_CODESIGN_PFX is set but osslsigncode isn't installed" >&2; exit 65; }
  [ -f "$EXVS2_CODESIGN_PFX" ] && [ -f "${EXVS2_CODESIGN_PASS_FILE:-}" ] || { echo "code signing needs EXVS2_CODESIGN_PFX and EXVS2_CODESIGN_PASS_FILE (files)" >&2; exit 65; }
  case "$(cd "$(dirname "$EXVS2_CODESIGN_PFX")" && pwd)/" in "$ROOT"/*) echo "refusing: the signing certificate is inside the repository." >&2; exit 65 ;; esac
  SIGN=1
fi

rm -rf "$OUT"; mkdir -p "$OUT/pub"
for RID in $RIDS; do
  D="$OUT/pub/exvs2-client-$RID"; mkdir -p "$D"
  for P in src/Exvs2.Client src/Exvs2.CardServer; do
    dotnet publish "$ROOT/$P" -c Release -r "$RID" --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:Version="$VERSION" -p:DebugType=none $TESTKEY "${RELPROPS[@]}" -o "$OUT/tmp-$RID" --nologo -v quiet
  done
  for F in exvs2-client exvs2-client.exe exvs2-card-server exvs2-card-server.exe exvs2-card-server.runtimeconfig.json; do
    [ -f "$OUT/tmp-$RID/$F" ] && cp "$OUT/tmp-$RID/$F" "$D/"
  done
  cp "$ROOT/notices/GAME-TABLES-NOTICE.txt" "$D/"
  cp "$ROOT/config/cardserver.example.json" "$D/"
  cp "$ROOT/docs/AIO.md" "$D/README-CLIENT.md"
  rm -rf "$OUT/tmp-$RID"
  if [[ "$RID" == linux-* ]]; then cp "$ROOT/tools/linux/exvs2-client.service" "$ROOT/tools/linux/install-user.sh" "$D/"; chmod 755 "$D/install-user.sh"; fi
  # [2026-11-28] the SO_REUSEADDR shim every Linux cab launch preloads (source: native/linux/exvs2reuse; no game data)
  # [2026-12-04] required: single-IP Linux cabs need it, so a missing compiler stops the release instead of skipping it
  if [[ "$RID" == linux-* ]]; then
    "$ROOT/tools/linux/build-shim.sh" "$RID" "$D/native/libexvs2reuse.so" \
      || { echo "refusing: the Linux shim didn't build for $RID. Install its compiler, or leave $RID out of --rids." >&2; exit 65; }
  fi
  # Official compiled hook: only the hook this Client trusts online (RELEASE_HOOK_STRICT=1).
  RELEASE_HOOK_STRICT=1 "$ROOT/packaging/bundle-hook.sh" "$D"
  printf 'client %s\nstandin %s\nhook %s\nversion %s\n' "$CLIENT_HEAD" "$STANDIN_HEAD" "$(cat "$D/hook/SHA256")" "$VERSION" > "$D/BUILD_COMMIT.txt"
  if [ "$SIGN" = 1 ] && [[ "$RID" == win-* ]]; then
    for X in "$D"/*.exe; do
      osslsigncode sign -pkcs12 "$EXVS2_CODESIGN_PFX" -readpass "$EXVS2_CODESIGN_PASS_FILE" -h sha256 -t http://timestamp.digicert.com -n "EXVS2 Client" -in "$X" -out "$X.signed"
      mv "$X.signed" "$X"
    done
  fi
  (cd "$D" && find . -type f ! -name FILES.sha256 -printf '%P\n' | LC_ALL=C sort | xargs -d '\n' sha256sum > FILES.sha256)
  (cd "$OUT/pub" && if [[ "$RID" == win-* ]]; then python3 -c 'import shutil,sys; shutil.make_archive(sys.argv[1], "zip", ".", sys.argv[2])' "../exvs2-client-$RID" "exvs2-client-$RID"
   else tar --owner=0 --group=0 -czf "../exvs2-client-$RID.tar.gz" "exvs2-client-$RID"; fi)
done

(cd "$OUT" && sha256sum $(ls exvs2-client-*.zip exvs2-client-*.tar.gz 2>/dev/null) > SHA256SUMS)
dotnet run --project "$ROOT/src/Exvs2.CardServer" -c Release "${RELPROPS[@]}" -- release sign --key "$KEY" "$OUT/SHA256SUMS"
# verifies against the keys built into the Client: fails if the private key doesn't match a public key in config/release/
dotnet run --project "$ROOT/src/Exvs2.CardServer" -c Release $TESTKEY "${RELPROPS[@]}" -- release verify "$OUT/SHA256SUMS"
rm -rf "$OUT/pub"

echo
echo "Release $VERSION ($CHANNEL) is in $OUT:"; ls -l "$OUT"
cat <<MSG

Nothing was uploaded. To publish (this posts to Discord through the repo webhooks), run yourself:
  git tag v$VERSION && git push origin v$VERSION
  gh release create v$VERSION $PRE --title "EXVS2 Client $VERSION" --notes-file CHANGELOG-$VERSION.md \\
    "$OUT"/exvs2-client-*.zip "$OUT"/exvs2-client-*.tar.gz "$OUT"/SHA256SUMS "$OUT"/SHA256SUMS.sig
MSG
