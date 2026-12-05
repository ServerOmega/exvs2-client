#!/usr/bin/env bash
# [2026-11-27 plan §9.6] NuGet vulnerability scan: every project in the solution, direct AND transitive packages,
# against the NuGet advisory database. Exit 0 = no known vulnerable package; 1 = at least one (listed); 2 = the scan
# itself failed (offline, restore error). make-release.sh runs this before building.
#
#   tools/security/nuget-audit.sh [--json OUT.json]
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
JSON=""
[ "${1:-}" = "--json" ] && JSON="${2:?--json needs a file}"
cd "$ROOT"
dotnet restore Exvs2CardServer.sln --nologo -v quiet >/dev/null || { echo "nuget-audit: restore failed" >&2; exit 2; }
OUTF="$(mktemp)"; trap 'rm -f "$OUTF"' EXIT
if ! dotnet list Exvs2CardServer.sln package --vulnerable --include-transitive --format json > "$OUTF" 2>/dev/null; then
  echo "nuget-audit: 'dotnet list package --vulnerable' failed (offline?)" >&2; exit 2
fi
[ -n "$JSON" ] && cp "$OUTF" "$JSON"
python3 - "$OUTF" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
hits = []
for p in d.get("projects", []):
    for fw in p.get("frameworks", []):
        for kind in ("topLevelPackages", "transitivePackages"):
            for pkg in fw.get(kind, []):
                for v in pkg.get("vulnerabilities", []):
                    hits.append((p["path"].split("/")[-1], fw.get("framework"), pkg["id"], pkg.get("resolvedVersion"), v.get("severity"), v.get("advisoryurl")))
for h in sorted(set(hits)):
    print("VULNERABLE  %s [%s]  %s %s  severity=%s  %s" % h)
print("nuget-audit: %d vulnerable package reference(s)" % len(set(hits)))
sys.exit(1 if hits else 0)
PY
