#!/usr/bin/env bash
# mise run proof <scenario...|all> --seed N
# Writes proof/out/<git-sha>/<scenario>/<seed>/summary.json (+ cast.cast when asciinema is on PATH).
#
# Fails closed. A run passes only when, after it, summary.json exists, holds exactly one JSON object,
# was written by this run (fresh random run id), names this sha, scenario and seed, says "completed": true and "passed": true, and
# holds every assertion the catalog declares for the scenario, all passed. A runner that exits 0
# early, crashes before writing, leaves a stale file, or an exit code lost by asciinema all fail.
# Exit code: 0 every run passed, 1 a run failed (or discovery failed), 2 usage error.
#
# Test seams (scripts/test-proof.sh only): PROOF_RUNNER (runner command; skips the build),
# PROOF_OUT (output root), PROOF_RECORD=0 (never record).
set -euo pipefail
cd "$(dirname "$0")/.."

usage() {
  echo "usage: mise run proof <scenario...|all> --seed N" >&2
  exit 2
}

fail() {
  echo "proof FAILED: $*" >&2
  exit 1
}

targets=()
seed=""
while [ $# -gt 0 ]; do
  case $1 in
    --seed)
      [ $# -ge 2 ] || usage
      seed=$2
      shift 2
      ;;
    -*) usage ;;
    *)
      targets+=("$1")
      shift
      ;;
  esac
done
[ "${#targets[@]}" -ge 1 ] || usage
[[ $seed =~ ^[0-9]+$ ]] || usage

sha=$(git rev-parse HEAD)
dirty=()
if [ -n "$(git status --porcelain)" ]; then dirty=(--dirty); fi
out_root=${PROOF_OUT:-proof/out}

if [ -n "${PROOF_RUNNER:-}" ]; then
  read -ra runner <<<"$PROOF_RUNNER"
else
  dotnet build proof/runner/CustodyLog.Proof.csproj -c Release -nologo -v quiet -clp:NoSummary
  runner=(dotnet proof/runner/bin/Release/net10.0/CustodyLog.Proof.dll)
fi

# Discovery. A failing, malformed or empty catalog is a failure, never "nothing to run".
catalog=$("${runner[@]}" catalog) || fail "runner catalog exited non-zero"
known=$(jq -r '.scenarios[].name' <<<"$catalog") || fail "runner catalog is not valid catalog JSON"
[ -n "$known" ] || fail "runner catalog lists no scenarios"

scenarios=()
if [ "${targets[*]}" = all ]; then
  mapfile -t scenarios <<<"$known"
else
  for t in "${targets[@]}"; do
    [ "$t" != all ] || usage
    if ! grep -qxF -- "$t" <<<"$known"; then
      echo "unknown scenario '$t'; known: $(tr '\n' ' ' <<<"$known")" >&2
      exit 2
    fi
    scenarios+=("$t")
  done
fi

record=0
if [ "${PROOF_RECORD:-auto}" != 0 ] && command -v asciinema >/dev/null 2>&1; then record=1; fi

# Prints one reason per line and returns 1 when the summary does not prove a fresh, complete pass.
check_summary() {
  local file=$1 scenario=$2 run_id=$3 expected reasons docs
  if [ ! -f "$file" ]; then
    echo "no summary.json (runner exited early or crashed before writing it)"
    return 1
  fi
  # Exactly one JSON document, an object: an empty file or extra documents never count as a summary.
  if ! docs=$(jq -rs 'map(type) | join(" ")' "$file" 2>/dev/null); then
    echo "summary.json is not valid JSON"
    return 1
  fi
  case $docs in
    object) ;;
    "")
      echo "summary.json is empty (no JSON document)"
      return 1
      ;;
    *" "*)
      echo "summary.json holds $(wc -w <<<"$docs") JSON documents, not one"
      return 1
      ;;
    *)
      echo "summary.json is a JSON $docs, not one JSON object"
      return 1
      ;;
  esac
  expected=$(jq -c --arg s "$scenario" '[.scenarios[] | select(.name == $s) | .assertions[]]' <<<"$catalog")
  if [ "$expected" = "[]" ]; then
    echo "catalog declares no assertions for $scenario"
    return 1
  fi
  if ! reasons=$(jq -r --arg sha "$sha" --arg scenario "$scenario" --arg seed "$seed" \
    --arg run "$run_id" --argjson expected "$expected" '
      (if .runId != $run then "run id \(.runId) is not this run (stale or foreign summary)" else empty end),
      (if .sha != $sha then "sha \(.sha) is not HEAD" else empty end),
      (if .scenario != $scenario then "scenario \(.scenario) is not \($scenario)" else empty end),
      (if .seed != ($seed | tonumber) then "seed \(.seed) is not \($seed)" else empty end),
      (if .completed != true then "completed is not true (runner stopped before cleanup finished)" else empty end),
      (if .passed != true then "passed is not true" else empty end),
      (.assertions | if type != "array" then "assertions is not a list"
        elif length == 0 then "no assertions recorded"
        else
          (.[] | select(type != "object" or .passed != true) | "assertion failed: \(.name? // .)"),
          (($expected - [.[] | objects | .name])[] | "expected assertion missing: \(.)")
        end)
    ' "$file"); then
    echo "summary.json is not valid JSON"
    return 1
  fi
  if [ -n "$reasons" ]; then
    echo "$reasons"
    return 1
  fi
}

status=0
for scenario in "${scenarios[@]}"; do
  dir="$out_root/$sha/$scenario/$seed"
  # Nothing from an earlier run may count for this one.
  rm -rf "$dir"
  mkdir -p "$dir"
  run_id=$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')
  [ "${#run_id}" -eq 32 ] || fail "could not generate a run id"
  args=(run "$scenario" --seed "$seed" --sha "$sha" --out-root "$out_root" --run-id "$run_id" "${dirty[@]}")
  set +e
  if [ "$record" -eq 1 ]; then
    command=$(printf '%q ' "${runner[@]}" "${args[@]}" --recording cast.cast)
    asciinema rec --quiet --overwrite --return --window-size 120x40 \
      --title "custody-log proof: $scenario seed $seed" --command "$command" "$dir/cast.cast"
    rc=$?
    # Without a terminal asciinema records headless; replay the output so it shows in logs.
    # asciinema 3.2.1 refuses "-" as the output ("file exists") without --overwrite.
    if [ ! -t 1 ] && [ -f "$dir/cast.cast" ]; then asciinema convert --overwrite -f txt "$dir/cast.cast" -; fi
  else
    "${runner[@]}" "${args[@]}" --note "asciinema not used; recording skipped"
    rc=$?
  fi
  set -e

  if reasons=$(check_summary "$dir/summary.json" "$scenario" "$run_id"); then reasons=""; fi
  if [ "$rc" -ne 0 ]; then reasons+="${reasons:+$'\n'}runner exited $rc"; fi
  if [ -n "$reasons" ]; then
    echo "proof FAILED: $scenario seed $seed (run $run_id):" >&2
    mapfile -t lines <<<"$reasons"
    printf '  - %s\n' "${lines[@]}" >&2
    status=1
  else
    echo "proof ok: $scenario seed $seed (run $run_id, $dir/summary.json)"
  fi
done

exit "$status"
