#!/usr/bin/env bash
# mise run proof:pack [--run-tests] [--release] [--name NAME]
# Packs the proof of HEAD into proof/out/proof-pack-<NAME>.zip (NAME: the tag at HEAD, else the sha):
#   index.json                          mode, notes; scenario -> passed, seeds, image digests, assertion counts;
#                                       test and mutation counts
#   <sha>/<scenario>/<seed>/            summary.json, cast.cast, containers.log, trace.json (from mise run proof)
#   <sha>/tests/{unit,integration}/     TRX reports (xUnit v3 --report-xunit-trx)
#   <sha>/mutation/                     the latest Stryker report of core (core/StrykerOutput), when present
# --run-tests runs the unit tests and the integration tests (scripts/test-integration.sh, Docker, host lock)
# first and writes their TRX reports; without it the reports must already be in proof/out/<sha>/tests/
# (CI downloads them there).
# --release (release.yml) also requires a cast.cast in every scenario run, a trace.json in every run of the
# trace scenario and the Stryker report. Without it (PR, local), a missing one is listed in index.json "notes".
#
# Fails closed, independent of proof.sh: every scenario of the runner catalog and of
# proof/scenarios/inventory.txt needs a summary for this sha; every summary must be exactly one JSON object
# that names a run id, this sha and its folder's scenario and seed, says completed and passed, and lists every
# assertion the runner catalog declares for the scenario, all passed. Both test folders must hold at least one
# TRX report with no failures.
# Test seams (scripts/test-proof-pack.sh only): PROOF_OUT (output root), PACK_SHA (sha instead of HEAD),
# PACK_RUNNER (runner command for the catalog; skips the build), PACK_STRYKER (Stryker output folder).
set -euo pipefail
cd "$(dirname "$0")/.."

fail() {
  echo "proof-pack FAILED: $*" >&2
  exit 1
}

run_tests=0
release=0
name=""
while [ $# -gt 0 ]; do
  case $1 in
    --run-tests)
      run_tests=1
      shift
      ;;
    --release)
      release=1
      shift
      ;;
    --name)
      [ $# -ge 2 ] || fail "--name needs a value"
      name=$2
      shift 2
      ;;
    *)
      echo "usage: mise run proof:pack [--run-tests] [--release] [--name NAME]" >&2
      exit 2
      ;;
  esac
done

sha=${PACK_SHA:-$(git rev-parse HEAD)}
if [ -z "$name" ]; then
  name=$(git describe --exact-match --tags HEAD 2>/dev/null) || name=$sha
fi
[[ $name =~ ^[A-Za-z0-9._-]+$ ]] || fail "pack name '$name' has characters other than A-Z a-z 0-9 . _ -"
out_root=${PROOF_OUT:-proof/out}
out="$out_root/$sha"
tests="$out/tests"

if [ "$run_tests" -eq 1 ]; then
  rm -rf "$tests"
  dotnet test --solution CustodyLog.slnx -c Release --report-xunit-trx --report-xunit-trx-filename tests.trx \
    --results-directory "$tests/unit" --results-directory-layout per-module
  bash scripts/test-integration.sh --report-xunit-trx --report-xunit-trx-filename tests.trx \
    --results-directory "$tests/integration" --results-directory-layout per-module
fi

[ -d "$out" ] || fail "no proof output for $sha in $out (run: mise run proof all --seed N)"

# The catalog (scenarios and their expected assertions) comes from the runner, never from the summaries.
if [ -n "${PACK_RUNNER:-}" ]; then
  read -ra runner <<<"$PACK_RUNNER"
else
  dotnet build proof/runner/CustodyLog.Proof.csproj -c Release -nologo -v quiet -clp:NoSummary >&2
  runner=(dotnet proof/runner/bin/Release/net10.0/CustodyLog.Proof.dll)
fi
catalog=$("${runner[@]}" catalog) || fail "runner catalog exited non-zero"
known=$(jq -r '.scenarios[].name' <<<"$catalog") || fail "runner catalog is not valid catalog JSON"
[ -n "$known" ] || fail "runner catalog lists no scenarios"

mapfile -t inventory < <(sed -E 's/#.*//; s/[[:space:]]+//g; /^$/d' proof/scenarios/inventory.txt)
[ "${#inventory[@]}" -gt 0 ] || fail "proof/scenarios/inventory.txt lists no scenarios"
mapfile -t summaries < <(find "$out" -mindepth 3 -maxdepth 3 -name summary.json -type f | sort)
[ "${#summaries[@]}" -gt 0 ] || fail "no summary.json under $out"

# check_summary <out>/<scenario>/<seed>/summary.json: prints one problem per line.
check_summary() {
  local file=$1 scenario seed docs expected
  seed=$(basename "$(dirname "$file")")
  scenario=$(basename "$(dirname "$(dirname "$file")")")
  # Exactly one JSON document, an object: an empty file or extra documents never count as a summary.
  if ! docs=$(jq -rs 'map(type) | join(" ")' "$file" 2>/dev/null); then
    echo "$file: not valid JSON"
    return
  fi
  case $docs in
    object) ;;
    "")
      echo "$file: is empty (no JSON document)"
      return
      ;;
    *" "*)
      echo "$file: holds $(wc -w <<<"$docs") JSON documents, not one"
      return
      ;;
    *)
      echo "$file: is a JSON $docs, not one JSON object"
      return
      ;;
  esac
  expected=$(jq -c --arg s "$scenario" '[.scenarios[] | select(.name == $s) | .assertions[]]' <<<"$catalog")
  if [ "$expected" = "[]" ]; then
    echo "$file: scenario $scenario is not in the runner catalog (or declares no assertions)"
    return
  fi
  jq -r --arg f "$file" --arg sha "$sha" --arg scenario "$scenario" --arg seed "$seed" \
    --argjson expected "$expected" '
    (if (.runId | type) != "string" or .runId == "" then "\($f): no run id" else empty end),
    (if .sha != $sha then "\($f): sha \(.sha) is not \($sha)" else empty end),
    (if .scenario != $scenario then "\($f): scenario \(.scenario) is not \($scenario)" else empty end),
    (if (.seed | type) != "number" or (.seed | tostring) != $seed then "\($f): seed \(.seed) is not \($seed)" else empty end),
    (if .completed != true then "\($f): not completed" else empty end),
    (if .passed != true then "\($f): not passed" else empty end),
    (.assertions | if type != "array" then "\($f): assertions is not a list"
      elif length == 0 then "\($f): no assertions recorded"
      else
        (.[] | select(type != "object" or .passed != true) | "\($f): assertion failed: \(.name? // .)"),
        (($expected - [.[] | objects | .name])[] | "\($f): expected assertion missing: \(.)")
      end)
  ' "$file" || echo "$file: could not be checked"
}

# Scenarios: every summary proves a pass; every catalog and inventory scenario has at least one.
problems=""
for f in "${summaries[@]}"; do
  problems+=$(check_summary "$f")$'\n'
done
problems=$(sed '/^$/d' <<<"$problems")
[ -z "$problems" ] || fail $'\n'"$problems"
present=$(for f in "${summaries[@]}"; do basename "$(dirname "$(dirname "$f")")"; done | sort -u)
for scenario in "${inventory[@]}"; do
  grep -qxF -- "$scenario" <<<"$known" || fail "inventory scenario $scenario is not in the runner catalog"
done
while IFS= read -r scenario; do
  grep -qxF -- "$scenario" <<<"$present" || fail "no summary for scenario $scenario (run: mise run proof all --seed N)"
done <<<"$known"

# Artifacts: recordings, the trace, the Stryker report. Required with --release, otherwise noted.
missing=()
for f in "${summaries[@]}"; do
  dir=$(dirname "$f")
  [ -s "$dir/cast.cast" ] || missing+=("no cast.cast in $dir")
  if [ "$(basename "$(dirname "$dir")")" = trace ] && ! jq -e 'type == "object"' "$dir/trace.json" >/dev/null 2>&1; then
    missing+=("no trace.json (one JSON object) in $dir")
  fi
done
stryker=${PACK_STRYKER:-core/StrykerOutput}
report_dir=""
if [ -d "$stryker" ]; then
  report_dir=$(find "$stryker" -mindepth 2 -maxdepth 2 -type d -name reports | sort | tail -n 1)
fi
if [ -z "$report_dir" ] || [ ! -f "$report_dir/mutation-report.json" ]; then
  missing+=("no Stryker mutation report under $stryker")
  report_dir=""
fi
if [ "$release" -eq 1 ]; then
  [ "${#missing[@]}" -eq 0 ] || fail "release pack incomplete:"$'\n'"$(printf '%s\n' "${missing[@]}")"
  mode=release
  notes='[]'
else
  mode=local
  notes=$(jq -n '["local pack: recordings, trace and mutation report are not required"] + $ARGS.positional' \
    --args "${missing[@]}")
fi

# Tests: TRX counters per folder (xUnit writes one report per test module).
trx_counts() {
  local dir=$1 files total=0 passed=0 failed=0 executed=0 f t p x e
  mapfile -t files < <(find "$dir" -name '*.trx' -type f 2>/dev/null | sort)
  [ "${#files[@]}" -gt 0 ] || fail "no TRX report under $dir (use --run-tests, or download the CI test reports)"
  for f in "${files[@]}"; do
    t=$(grep -o '<Counters [^>]*' "$f" | grep -o ' total="[0-9]*"' | grep -o '[0-9]*') || fail "$f has no Counters"
    e=$(grep -o '<Counters [^>]*' "$f" | grep -o ' executed="[0-9]*"' | grep -o '[0-9]*')
    p=$(grep -o '<Counters [^>]*' "$f" | grep -o ' passed="[0-9]*"' | grep -o '[0-9]*')
    x=$(grep -o '<Counters [^>]*' "$f" | grep -o ' failed="[0-9]*"' | grep -o '[0-9]*')
    total=$((total + t))
    executed=$((executed + e))
    passed=$((passed + p))
    failed=$((failed + x))
  done
  [ "$failed" -eq 0 ] || fail "$failed failed test(s) in $dir"
  [ "$passed" -gt 0 ] || fail "no passed test in $dir"
  jq -n --argjson reports "${#files[@]}" --argjson total "$total" --argjson executed "$executed" \
    --argjson passed "$passed" --argjson failed "$failed" \
    '{reports: $reports, total: $total, executed: $executed, passed: $passed, failed: $failed}'
}
unit=$(trx_counts "$tests/unit")
integration=$(trx_counts "$tests/integration")

# Mutation: the newest Stryker report of core, when there is one (found above).
mutation='{"present": false}'
rm -rf "$out/mutation"
if [ -n "$report_dir" ]; then
  mkdir -p "$out/mutation"
  cp "$report_dir"/* "$out/mutation/"
  mutation=$(jq '
    [.files[].mutants[].status] as $s
    | ($s | map(select(. == "Killed")) | length) as $killed
    | ($s | map(select(. == "Timeout")) | length) as $timeout
    | ($s | map(select(. == "Survived")) | length) as $survived
    | ($s | map(select(. == "NoCoverage")) | length) as $nocov
    | {present: true, killed: $killed, timeout: $timeout, survived: $survived, noCoverage: $nocov,
       score: (if ($killed + $timeout + $survived + $nocov) == 0 then null
               else ((($killed + $timeout) * 10000 / ($killed + $timeout + $survived + $nocov)) | round / 100) end)}
  ' "$out/mutation/mutation-report.json") || fail "the Stryker report is not valid JSON"
fi

stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
jq -s --arg sha "$sha" --arg name "$name" --arg mode "$mode" --argjson notes "$notes" \
  --argjson unit "$unit" --argjson integration "$integration" --argjson mutation "$mutation" '
  {
    sha: $sha,
    name: $name,
    mode: $mode,
    notes: $notes,
    scenarios: (group_by(.scenario) | map({
      key: .[0].scenario,
      value: {
        passed: all(.[]; .passed and .completed),
        seeds: (map(.seed) | sort),
        durationMs: (map({key: (.seed | tostring), value: .durationMs}) | from_entries),
        assertions: {passed: (map(.assertions[] | select(.passed)) | length), total: (map(.assertions[]) | length)},
        imageDigests: (map(.imageDigests) | add),
        recorded: all(.[]; .recording != null)
      }
    }) | from_entries),
    tests: {unit: $unit, integration: $integration},
    mutation: $mutation
  }' "${summaries[@]}" >"$stage/index.json"
cp -R "$out" "$stage/$sha"

zip="$out_root/proof-pack-$name.zip"
rm -f "$zip"
zip_path=$(realpath -m "$zip")
(cd "$stage" && python3 -I -m zipfile -c "$zip_path" index.json "$sha")
echo "proof-pack ok: $zip"
python3 -I -m zipfile -l "$zip"
