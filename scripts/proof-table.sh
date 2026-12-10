#!/usr/bin/env bash
# Prints a Markdown invariant table from every summary.json under the given directory (default proof/out).
# CI appends it to $GITHUB_STEP_SUMMARY.
set -euo pipefail

root=${1:-proof/out}
mapfile -t files < <(find "$root" -name summary.json -type f 2>/dev/null | sort)

echo "## Proof"
echo
if [ "${#files[@]}" -eq 0 ]; then
  echo "No summary.json found under \`$root\`."
  exit 0
fi

echo "| Scenario | Seed | Invariant | Result | Detail |"
echo "|---|---|---|---|---|"
for f in "${files[@]}"; do
  jq -r '
    def cell: tostring | gsub("\\|"; "\\|") | gsub("\n"; " ") | .[0:200];
    . as $s
    | .assertions[]
    | "| \($s.scenario | cell) | \($s.seed) | \(.name | cell) | \(if .passed then "pass" else "**FAIL**" end) | \(.detail | cell) |"
  ' "$f"
done
echo
for f in "${files[@]}"; do
  jq -r '"- `\(.scenario)` seed \(.seed) at `\(.sha[0:12])`: \(if .passed then "passed" else "**failed**" end) in \(.durationMs) ms; recording: \(.recording // "none")\(if (.notes | length) > 0 then " (" + (.notes | join("; ")) + ")" else "" end)"' "$f"
done
