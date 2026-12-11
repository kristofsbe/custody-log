#!/usr/bin/env bash
# Tests scripts/check-critical-mutants.sh on small fake Stryker reports (no Stryker run). Run by verify.
# Also checks that gates/critical-mutants.json is well formed.
set -euo pipefail
cd "$(dirname "$0")/.."

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failures=0

jq -e '
  (.floor | type == "number")
  and (.mutants | length > 0)
  and all(.mutants[]; (.id | type == "number") and ([.file, .method, .mutator, .original, .replacement]
        | all(type == "string" and length > 0)))
  and all(.mutants[]; (.sites // 1) | type == "number" and . >= 1 and . == floor)
  and ([.mutants[].id] | length == (unique | length))
' gates/critical-mutants.json >/dev/null || {
  echo "test-critical-mutants FAILED: gates/critical-mutants.json is not well formed"
  exit 1
}
echo "ok   gates/critical-mutants.json is well formed"

cat >"$tmp/gate.json" <<'JSON'
{
  "floor": 60,
  "mutants": [
    {"id": 1, "file": "Verification/ChainVerifier.cs", "method": "ChainWalk.Check", "mutator": "Equality mutation",
     "original": "row.Seq > expectedSeq", "replacement": "row.Seq >= expectedSeq"},
    {"id": 2, "file": "Handovers/HandoverRules.cs", "method": "Resolve", "mutator": "Equality mutation",
     "original": "dbNow >= request.ExpiresAt", "replacement": "dbNow > request.ExpiresAt"},
    {"id": 3, "file": "Handovers/HandoverRules.cs", "method": "Resolve and Expire", "mutator": "Equality mutation",
     "original": "s != P", "replacement": "s == P", "sites": 2}
  ]
}
JSON

# report <status of critical 1> <status of critical 2> <status of a non-critical mutant> <line of mutant 1>
#        [<status of critical 3, site A> <status of critical 3, site B> <line of site B>]
# Critical 3 has two sites (lines 2 and 3 of HandoverRules.cs); site B on line 1 points elsewhere.
report() {
  jq -n --arg s1 "$1" --arg s2 "$2" --arg s3 "$3" --argjson l1 "$4" --arg s5 "${5:-Killed}" --arg s6 "${6:-Killed}" \
    --argjson l6 "${7:-3}" '
    {schemaVersion: "1", thresholds: {high: 80, low: 60}, files: {
      "/src/core/CustodyLog.Core/Verification/ChainVerifier.cs": {language: "cs",
        source: "class C\n{\n    // moved\n    bool Gap() =>\n        row.Seq > expectedSeq;\n    string M() => \"x\";\n}\n",
        mutants: [
          {id: "1", mutatorName: "Equality mutation", replacement: "row.Seq >= expectedSeq", status: $s1,
           location: {start: {line: $l1, column: 9}, end: {line: $l1, column: 30}}},
          {id: "2", mutatorName: "Equality mutation", replacement: "row.Seq < expectedSeq", status: "Killed",
           location: {start: {line: $l1, column: 9}, end: {line: $l1, column: 30}}},
          {id: "3", mutatorName: "String mutation", replacement: "\"\"", status: $s3,
           location: {start: {line: 6, column: 19}, end: {line: 6, column: 22}}}
        ]},
      "/src/core/CustodyLog.Core/Handovers/HandoverRules.cs": {language: "cs",
        source: "bool Overdue() => dbNow >= request.ExpiresAt;\nbool R() => s != P;\nbool E() => s != P;\n",
        mutants: [
          {id: "4", mutatorName: "Equality mutation", replacement: "dbNow > request.ExpiresAt", status: $s2,
           location: {start: {line: 1, column: 19}, end: {line: 1, column: 45}}},
          {id: "5", mutatorName: "Equality mutation", replacement: "s == P", status: $s5,
           location: {start: {line: 2, column: 13}, end: {line: 2, column: 19}}},
          {id: "6", mutatorName: "Equality mutation", replacement: "s == P", status: $s6,
           location: {start: {line: $l6, column: 13}, end: {line: $l6, column: 19}}}
        ]}
    }}'
}

# expect <exit code> <output substring> <label> <report args...>
expect() {
  local want=$1 reason=$2 label=$3 output rc
  shift 3
  report "$@" >"$tmp/report.json"
  set +e
  output=$(bash scripts/check-critical-mutants.sh "$tmp/report.json" "$tmp/gate.json" 2>&1)
  rc=$?
  set -e
  if [ "$rc" -eq "$want" ] && grep -qF -- "$reason" <<<"$output"; then
    echo "ok   exit $rc  $label"
  else
    echo "FAIL $label: wanted exit $want ($reason), got $rc. Output:"
    mapfile -t lines <<<"$output"
    printf '     | %s\n' "${lines[@]}"
    failures=$((failures + 1))
  fi
}

expect 0 "check-critical-mutants ok" "all critical mutants killed, score above floor" Killed Killed Killed 5
expect 0 "check-critical-mutants ok" "a non-critical survivor is allowed" Killed Killed Survived 5
expect 0 "ok   critical mutant 3 Killed,Killed" "a two-site critical mutant killed at both sites" Killed Killed Killed 5
expect 1 "FAIL critical mutant 1 Survived" "one critical survivor" Survived Killed Killed 5
expect 1 "FAIL critical mutant 2 NoCoverage" "critical mutant without coverage" Killed NoCoverage Killed 5
expect 1 "FAIL critical mutant 2 Ignored" "critical mutant ignored by a filter" Killed Ignored Killed 5
expect 1 "FAIL critical mutant 2 Timeout" "critical mutant timed out (not Killed)" Killed Timeout Killed 5
expect 1 "FAIL critical mutant 2 CompileError" "critical mutant does not compile" Killed CompileError Killed 5
expect 1 "FAIL critical mutant 2 killed" "status must be Killed exactly (case)" Killed killed Killed 5
expect 1 "not found in the report" "critical mutant no longer generated (location points elsewhere)" Killed Killed Killed 4
expect 1 "FAIL critical mutant 3 Killed,Timeout" "a two-site critical mutant timed out at one site" Killed Killed Killed 5 Killed Timeout
expect 1 "FAIL critical mutant 3 found at 1 of 2 sites" "a two-site critical mutant found at one site only" Killed Killed Killed 5 Killed Killed 1
# The last case needs a low score without a critical survivor: raise the floor instead.
jq '.floor = 90' "$tmp/gate.json" >"$tmp/g" && mv "$tmp/g" "$tmp/gate.json"
expect 1 "below the floor" "score below the floor" Killed Killed Survived 5

set +e
output=$(bash scripts/check-critical-mutants.sh "$tmp/missing.json" "$tmp/gate.json" 2>&1)
rc=$?
set -e
if [ "$rc" -eq 2 ]; then echo "ok   exit 2  missing report"; else
  echo "FAIL missing report: wanted exit 2, got $rc: $output"
  failures=$((failures + 1))
fi

if [ "$failures" -ne 0 ]; then
  echo "test-critical-mutants FAILED: $failures case(s)"
  exit 1
fi
echo "test-critical-mutants ok: the mutation gate fails on critical survivors, missing mutants and a low score"
