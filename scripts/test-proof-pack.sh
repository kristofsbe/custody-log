#!/usr/bin/env bash
# Tests that scripts/proof-pack.sh packs a complete proof and refuses an incomplete or failed one. Run by verify.
# Builds fake proof output (one summary per inventory scenario, TRX reports) in a temp folder.
set -euo pipefail
cd "$(dirname "$0")/.."

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
sha=0123456789abcdef0123456789abcdef01234567
failures=0
mapfile -t inventory < <(sed -E 's/#.*//; s/[[:space:]]+//g; /^$/d' proof/scenarios/inventory.txt)

# setup: a complete, passing proof for $sha.
setup() {
  rm -rf "$tmp/out"
  local scenario dir kind
  for scenario in "${inventory[@]}"; do
    dir="$tmp/out/$sha/$scenario/1"
    mkdir -p "$dir"
    jq -n --arg sha "$sha" --arg s "$scenario" '{runId: "r", sha: $sha, scenario: $s, seed: 1, durationMs: 10,
      imageDigests: {database: "image@sha256:00"}, assertions: [{name: "a", passed: true, detail: ""}],
      recording: "cast.cast", completed: true, passed: true}' >"$dir/summary.json"
  done
  for kind in unit integration; do
    mkdir -p "$tmp/out/$sha/tests/$kind/m"
    echo '<TestRun><ResultSummary><Counters total="3" executed="3" passed="3" failed="0" /></ResultSummary></TestRun>' \
      >"$tmp/out/$sha/tests/$kind/m/r.trx"
  done
}

# expect <pass|fail> <reason substring or -> <label> (proof output prepared by the caller)
expect() {
  local want=$1 reason=$2 label=$3 output rc
  set +e
  output=$(env PROOF_OUT="$tmp/out" PACK_SHA="$sha" bash scripts/proof-pack.sh --name test 2>&1)
  rc=$?
  set -e
  if [ "$want" = pass ] && [ "$rc" -eq 0 ]; then
    echo "ok   pass  $label"
  elif [ "$want" = fail ] && [ "$rc" -eq 1 ] && grep -qF -- "$reason" <<<"$output"; then
    echo "ok   fail  $label: $reason"
  else
    echo "FAIL $label: wanted $want ($reason), got exit $rc. Output:"
    mapfile -t lines <<<"$output"
    printf '     | %s\n' "${lines[@]}"
    failures=$((failures + 1))
  fi
}

setup
expect pass - "complete proof"
zip="$tmp/out/proof-pack-test.zip"
if ! grep -q '^index.json ' <<<"$(python3 -I -m zipfile -l "$zip")"; then
  echo "FAIL complete proof: the zip has no top-level index.json"
  failures=$((failures + 1))
fi
packed=$(python3 -I -c 'import json, sys, zipfile; print(len(json.load(zipfile.ZipFile(sys.argv[1]).open("index.json"))["scenarios"]))' "$zip")
if [ "$packed" -ne "${#inventory[@]}" ]; then
  echo "FAIL complete proof: index.json lists $packed scenarios, inventory ${#inventory[@]}"
  failures=$((failures + 1))
fi

setup
jq '.passed = false' "$tmp/out/$sha/${inventory[0]}/1/summary.json" >"$tmp/s" && mv "$tmp/s" "$tmp/out/$sha/${inventory[0]}/1/summary.json"
expect fail "not passed" "failed scenario"

setup
jq '.assertions[0].passed = false' "$tmp/out/$sha/${inventory[0]}/1/summary.json" >"$tmp/s" && mv "$tmp/s" "$tmp/out/$sha/${inventory[0]}/1/summary.json"
expect fail "assertion failed: a" "failed assertion"

setup
jq '.completed = false' "$tmp/out/$sha/${inventory[0]}/1/summary.json" >"$tmp/s" && mv "$tmp/s" "$tmp/out/$sha/${inventory[0]}/1/summary.json"
expect fail "not completed" "run stopped before cleanup"

setup
jq '.sha = "ffff"' "$tmp/out/$sha/${inventory[0]}/1/summary.json" >"$tmp/s" && mv "$tmp/s" "$tmp/out/$sha/${inventory[0]}/1/summary.json"
expect fail "is not $sha" "summary of another sha"

setup
rm -r "${tmp:?}/out/$sha/${inventory[-1]}"
expect fail "no summary for scenario ${inventory[-1]}" "missing scenario"

setup
rm -r "${tmp:?}/out/$sha/tests/integration"
expect fail "no TRX report under" "missing integration reports"

setup
sed -i 's/failed="0"/failed="1"/' "$tmp/out/$sha/tests/unit/m/r.trx"
expect fail "failed test(s)" "failed unit test"

setup
rm -r "${tmp:?}/out/$sha"
expect fail "no proof output" "no proof output"

if [ "$failures" -ne 0 ]; then
  echo "test-proof-pack FAILED: $failures case(s)"
  exit 1
fi
echo "test-proof-pack ok: proof-pack.sh refuses incomplete or failed proof"
