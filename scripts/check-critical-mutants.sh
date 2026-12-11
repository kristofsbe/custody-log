#!/usr/bin/env bash
# scripts/check-critical-mutants.sh [mutation-report.json] [critical-mutants.json]
# The mutation gate. Reads a Stryker JSON report (default: the newest core/StrykerOutput/*/reports/
# mutation-report.json) and gates/critical-mutants.json, and fails (exit 1) when:
#   - a critical mutant is not in the report (code moved or renamed: update gates/critical-mutants.json);
#   - a critical mutant with "sites": N is found at fewer than N distinct locations (default 1);
#   - a matched mutant has any status other than Killed, exactly (Timeout, Survived, NoCoverage,
#     CompileError, Ignored, ... all fail: a critical mutant must be killed by an assertion);
#   - the mutation score is below the floor.
# A critical mutant is matched on file (path suffix), Stryker mutator name, the original code (cut from the
# report's source at the mutant's location) and the replacement, whitespace collapsed; never on line numbers.
# Score = (killed + timeout) / (killed + timeout + survived + no coverage) * 100, as Stryker computes it.
# Exit code: 0 gate passed, 1 gate failed, 2 usage error or unreadable input.
set -euo pipefail
cd "$(dirname "$0")/.."

report=${1:-}
gate=${2:-gates/critical-mutants.json}
if [ -z "$report" ]; then
  if [ -d core/StrykerOutput ]; then
    report=$(find core/StrykerOutput -mindepth 3 -maxdepth 3 -path '*/reports/mutation-report.json' -type f | sort | tail -n 1)
  fi
  [ -n "$report" ] || {
    echo "check-critical-mutants: no Stryker report under core/StrykerOutput (run Stryker first)" >&2
    exit 2
  }
fi
for f in "$report" "$gate"; do
  jq empty "$f" 2>/dev/null || {
    echo "check-critical-mutants: $f is missing or not valid JSON" >&2
    exit 2
  }
done

# One line per critical mutant: "<id>\t<sites found>\t<sites named>\t<status list>\t<description>",
# then a score line.
result=$(jq -r --slurpfile gate "$gate" '
  def norm: gsub("\\s+"; " ") | ltrimstr(" ") | rtrimstr(" ");
  # The source text between two 1-based (line, column) positions; the end column is exclusive.
  def cut($src; $loc):
    ($src | split("\n")) as $lines
    | [range($loc.start.line - 1; $loc.end.line) as $i
       | $lines[$i]
       | if $i == $loc.start.line - 1 and $i == $loc.end.line - 1 then .[$loc.start.column - 1:$loc.end.column - 1]
         elif $i == $loc.start.line - 1 then .[$loc.start.column - 1:]
         elif $i == $loc.end.line - 1 then .[:$loc.end.column - 1]
         else . end]
    | join("\n");
  [.files | to_entries[] | .key as $file | .value.source as $src
   | .value.mutants[]
   | {file: $file, mutator: .mutatorName, status: .status,
      location: .location, original: (cut($src; .location) | norm), replacement: (.replacement | norm)}] as $mutants
  | ($gate[0].mutants[] as $c
     | [$mutants[] | select((.file | endswith("/" + $c.file)) and .mutator == $c.mutator
                            and .original == ($c.original | norm) and .replacement == ($c.replacement | norm))]
     | "\($c.id)\t\(map([.file, .location]) | unique | length)\t\($c.sites // 1)\t\(if length == 0 then "-" else (map(.status) | join(",")) end)\t\($c.file) \($c.method): \($c.original) -> \($c.replacement) [\($c.mutator)]"),
    ([$mutants[] | .status] as $s
     | ($s | map(select(. == "Killed" or . == "Timeout")) | length) as $detected
     | ($s | map(select(. == "Survived" or . == "NoCoverage")) | length) as $undetected
     | "score\t\(if $detected + $undetected == 0 then 0 else ($detected * 10000 / ($detected + $undetected) | floor) / 100 end)\t\($gate[0].floor)\t\($detected)\t\($undetected)")
' "$report") || {
  echo "check-critical-mutants: could not read $report with $gate" >&2
  exit 2
}

failures=0
while IFS=$'\t' read -r id found sites statuses description; do
  [ "$id" != score ] || continue
  if [ "$found" -eq 0 ]; then
    echo "FAIL critical mutant $id not found in the report: $description"
    failures=$((failures + 1))
  elif [ "$found" -lt "$sites" ]; then
    echo "FAIL critical mutant $id found at $found of $sites sites ($statuses): $description"
    failures=$((failures + 1))
  elif grep -qvxF Killed <<<"${statuses//,/$'\n'}"; then
    echo "FAIL critical mutant $id $statuses: $description"
    failures=$((failures + 1))
  else
    echo "ok   critical mutant $id $statuses: $description"
  fi
done <<<"$result"

IFS=$'\t' read -r _ score floor detected undetected < <(grep '^score' <<<"$result")
if awk -v s="$score" -v f="$floor" 'BEGIN { exit !(s + 0 < f + 0) }'; then
  echo "FAIL mutation score $score % is below the floor $floor % ($detected detected, $undetected undetected)"
  failures=$((failures + 1))
else
  echo "ok   mutation score $score % (floor $floor %; $detected detected, $undetected undetected)"
fi

if [ "$failures" -ne 0 ]; then
  echo "check-critical-mutants FAILED: $failures problem(s) in $report"
  exit 1
fi
echo "check-critical-mutants ok: $report"
