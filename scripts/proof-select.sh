#!/usr/bin/env bash
# scripts/proof-select.sh <base-sha>
# Prints the proof scenarios a PR must run, on one line: "all" or space-separated names. Reasons go to
# stderr. Never selects nothing silently:
#   - every changed path counts, both sides of a rename and deleted paths included;
#   - a path under a catalog SelectsAll prefix selects all;
#   - a path under a scenario's Covers prefix selects that scenario;
#   - a path in neither and not under a SelectsNone prefix is ambiguous and selects all;
#   - when only SelectsNone paths changed, it selects smoke and says so.
# Fails (exit 1) when a scenario in the base inventory (proof/scenarios/inventory.txt) is missing at
# HEAD, unless GATE_CHANGE=1 (CI sets it from the PR's gate-change label).
# Test seam (scripts/test-proof-select.sh only): PROOF_RUNNER (runner command; skips the build).
set -euo pipefail
cd "$(dirname "$0")/.."

fail() {
  echo "proof-select FAILED: $*" >&2
  exit 1
}
say() { echo "proof-select: $*" >&2; }

[ $# -eq 1 ] || {
  echo "usage: scripts/proof-select.sh <base-sha>" >&2
  exit 2
}
base=$1
git rev-parse --verify --quiet "$base^{commit}" >/dev/null ||
  fail "base $base is not a known commit (check out with enough history)"

if [ -n "${PROOF_RUNNER:-}" ]; then
  read -ra runner <<<"$PROOF_RUNNER"
else
  dotnet build proof/runner/CustodyLog.Proof.csproj -c Release -nologo -v quiet -clp:NoSummary >&2
  runner=(dotnet proof/runner/bin/Release/net10.0/CustodyLog.Proof.dll)
fi
catalog=$("${runner[@]}" catalog) || fail "runner catalog exited non-zero"
names=$(jq -r '.scenarios[].name' <<<"$catalog") || fail "runner catalog is not valid catalog JSON"
[ -n "$names" ] || fail "runner catalog lists no scenarios"

# Removed scenarios: base inventory minus HEAD catalog.
inventory=proof/scenarios/inventory.txt
if git cat-file -e "$base:$inventory" 2>/dev/null; then
  base_names=$(git show "$base:$inventory" | sed -E 's/#.*//; s/[[:space:]]+//g; /^$/d' | sort -u)
else
  base_names=""
  say "base has no $inventory; nothing to compare"
fi
removed=$(comm -23 <(printf '%s\n' "$base_names" | sed '/^$/d') <(sort -u <<<"$names"))
if [ -n "$removed" ]; then
  if [ "${GATE_CHANGE:-0}" = 1 ]; then
    say "scenarios removed with the gate-change label: $(tr '\n' ' ' <<<"$removed")"
  else
    fail "scenarios in the base inventory are missing at HEAD: $(tr '\n' ' ' <<<"$removed")(needs the gate-change label)"
  fi
fi

changes=$(git diff --name-status -M "$base"...HEAD) || fail "git diff against $base failed"
paths=$(awk -F'\t' '{ for (i = 2; i <= NF; i++) print $i }' <<<"$changes" | sed '/^$/d' | sort -u)

all_list=$(jq -r '.selectsAll[]' <<<"$catalog") || fail "catalog has no selectsAll list"
none_list=$(jq -r '.selectsNone[]' <<<"$catalog") || fail "catalog has no selectsNone list"
covers=$(jq -r '.scenarios[] | .name as $n | .covers[] | "\($n)\t\(.)"' <<<"$catalog") ||
  fail "catalog scenarios have no covers lists"
mapfile -t selects_all <<<"$all_list"
mapfile -t selects_none <<<"$none_list"

# A prefix ending in / matches everything below it; any other prefix matches that exact path.
matches() {
  local path=$1 prefix=$2
  if [[ $prefix == */ ]]; then [[ $path == "$prefix"* ]]; else [[ $path == "$prefix" ]]; fi
}

all=0
selected=()
while IFS= read -r path; do
  [ -n "$path" ] || continue
  for prefix in "${selects_all[@]}"; do
    if matches "$path" "$prefix"; then
      say "$path is shared code ($prefix): all"
      all=1
      continue 2
    fi
  done
  hit=0
  while IFS=$'\t' read -r name prefix; do
    if matches "$path" "$prefix"; then
      say "$path is covered by $name"
      selected+=("$name")
      hit=1
    fi
  done <<<"$covers"
  [ "$hit" -eq 0 ] || continue
  for prefix in "${selects_none[@]}"; do
    if matches "$path" "$prefix"; then
      say "$path cannot affect a scenario ($prefix)"
      continue 2
    fi
  done
  say "$path maps to no scenario (ambiguous): all"
  all=1
done <<<"$paths"

if [ "$all" -eq 1 ]; then
  echo all
elif [ "${#selected[@]}" -gt 0 ]; then
  printf '%s\n' "${selected[@]}" | sort -u | tr '\n' ' ' | sed 's/ $/\n/'
else
  grep -qxF smoke <<<"$names" || fail "nothing selected and the catalog has no smoke scenario"
  say "no changed path maps to a scenario; selecting smoke"
  echo smoke
fi
