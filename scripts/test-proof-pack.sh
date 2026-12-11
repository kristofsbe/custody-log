#!/usr/bin/env bash
# Tests that scripts/proof-pack.sh packs a complete proof and refuses an incomplete or failed one. Run by verify.
# Builds fake proof output (one summary, cast and, for trace, trace.json per inventory scenario, TRX reports,
# a Stryker report) in a temp folder, and serves the catalog from a fake runner (PACK_RUNNER).
set -euo pipefail
cd "$(dirname "$0")/.."

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
sha=0123456789abcdef0123456789abcdef01234567
failures=0
mapfile -t inventory < <(sed -E 's/#.*//; s/[[:space:]]+//g; /^$/d' proof/scenarios/inventory.txt)

# The fake runner's catalog: every inventory scenario expects assertions "a" and "b".
jq -n --args '{selectsAll: [], selectsNone: [], scenarios: [$ARGS.positional[] | {name: ., covers: ["x/"],
  assertions: ["a", "b"]}]}' "${inventory[@]}" >"$tmp/catalog.json"
cat >"$tmp/fake-runner.sh" <<FAKE
#!/usr/bin/env bash
[ "\$1" = catalog ] && cat "$tmp/catalog.json"
FAKE

# summary <scenario>: the path of its seed-1 summary.json.
summary() { echo "$tmp/out/$sha/$1/1/summary.json"; }

# edit <scenario> <jq filter>: rewrites that summary.
edit() {
  jq "$2" "$(summary "$1")" >"$tmp/s" && mv "$tmp/s" "$(summary "$1")"
}

# setup: a complete, passing release proof for $sha.
setup() {
  rm -rf "$tmp/out" "$tmp/stryker"
  local scenario dir kind
  for scenario in "${inventory[@]}"; do
    dir="$tmp/out/$sha/$scenario/1"
    mkdir -p "$dir"
    jq -n --arg sha "$sha" --arg s "$scenario" '{runId: "r", sha: $sha, scenario: $s, seed: 1, durationMs: 10,
      imageDigests: {database: "image@sha256:00"},
      assertions: [{name: "a", passed: true, detail: ""}, {name: "b", passed: true, detail: ""}],
      recording: "cast.cast", completed: true, passed: true}' >"$dir/summary.json"
    printf '{"version": 3}\n[0.1, "o", "x"]\n' >"$dir/cast.cast"
  done
  echo '{"spans": [{"name": "s"}]}' >"$tmp/out/$sha/trace/1/trace.json"
  mkdir -p "$tmp/stryker/2026-12-11.00-00-00/reports"
  echo '{"schemaVersion": "1", "files": {"a.cs": {"mutants": [{"status": "Killed"}]}}}' \
    >"$tmp/stryker/2026-12-11.00-00-00/reports/mutation-report.json"
  for kind in unit integration; do
    mkdir -p "$tmp/out/$sha/tests/$kind/m"
    echo '<TestRun><ResultSummary><Counters total="3" executed="3" passed="3" failed="0" /></ResultSummary></TestRun>' \
      >"$tmp/out/$sha/tests/$kind/m/r.trx"
  done
}

# expect <pass|fail> <reason substring or -> <label> [proof-pack.sh args...] (proof output prepared by the caller)
expect() {
  local want=$1 reason=$2 label=$3 output rc
  shift 3
  set +e
  output=$(env PROOF_OUT="$tmp/out" PACK_SHA="$sha" PACK_RUNNER="bash $tmp/fake-runner.sh" \
    PACK_STRYKER="$tmp/stryker" bash scripts/proof-pack.sh --name test "$@" 2>&1)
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
edit "${inventory[0]}" '.passed = false'
expect fail "not passed" "failed scenario"

setup
edit "${inventory[0]}" '.assertions[0].passed = false'
expect fail "assertion failed: a" "failed assertion"

setup
edit "${inventory[0]}" '.completed = false'
expect fail "not completed" "run stopped before cleanup"

setup
edit "${inventory[0]}" '.sha = "ffff"'
expect fail "is not $sha" "summary of another sha"

setup
edit "${inventory[0]}" '.assertions = []'
expect fail "no assertions recorded" "emptied assertion list"

setup
edit "${inventory[0]}" '.assertions |= map(select(.name != "b"))'
expect fail "expected assertion missing: b" "assertion of the catalog missing"

setup
: >"$(summary "${inventory[0]}")"
expect fail "is empty" "zero-byte summary"

setup
cat "$(summary "${inventory[0]}")" "$(summary "${inventory[0]}")" >"$tmp/s" && mv "$tmp/s" "$(summary "${inventory[0]}")"
expect fail "holds 2 JSON documents" "two concatenated summaries"

setup
edit "${inventory[0]}" '[.]'
expect fail "is a JSON array, not one JSON object" "summary as a JSON array"

setup
edit "${inventory[0]}" '.scenario = "other"'
expect fail "scenario other is not ${inventory[0]}" "summary in the folder of another scenario"

setup
edit "${inventory[0]}" '.seed = 2'
expect fail "seed 2 is not 1" "summary in the folder of another seed"

setup
mkdir -p "$tmp/out/$sha/unknown/1"
jq '.scenario = "unknown"' "$(summary "${inventory[0]}")" >"$tmp/out/$sha/unknown/1/summary.json"
expect fail "scenario unknown is not in the runner catalog" "scenario not in the catalog"

setup
expect pass - "release proof" --release

setup
rm "$tmp/out/$sha/${inventory[0]}/1/cast.cast"
expect fail "no cast.cast" "release: missing cast" --release

setup
rm "$tmp/out/$sha/trace/1/trace.json"
expect fail "no trace.json" "release: missing trace" --release

setup
rm -r "${tmp:?}/stryker"
expect fail "no Stryker mutation report" "release: missing mutation report" --release

setup
rm "$tmp/out/$sha/${inventory[0]}/1/cast.cast" "$tmp/out/$sha/trace/1/trace.json"
rm -r "${tmp:?}/stryker"
expect pass - "local pack without cast, trace and mutation report"
notes=$(python3 -I -c 'import json, sys, zipfile; i = json.load(zipfile.ZipFile(sys.argv[1]).open("index.json")); print(i.get("mode", "")); print("\n".join(i.get("notes", [])))' "$tmp/out/proof-pack-test.zip")
for want in local "no cast.cast" "no trace.json" "no Stryker mutation report"; do
  if ! grep -qF -- "$want" <<<"$notes"; then
    echo "FAIL local pack: index.json mode/notes do not mention '$want': $notes"
    failures=$((failures + 1))
  fi
done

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
