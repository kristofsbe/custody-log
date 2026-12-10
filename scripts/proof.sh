#!/usr/bin/env bash
# mise run proof <scenario|all> --seed N
# Writes proof/out/<git-sha>/<scenario>/<seed>/summary.json (+ cast.cast when asciinema is on PATH).
# Exit code: 0 all assertions passed, 1 an assertion failed, 2 usage error.
set -euo pipefail
cd "$(dirname "$0")/.."

usage() {
  echo "usage: mise run proof <scenario|all> --seed N" >&2
  exit 2
}

[ $# -ge 1 ] || usage
target=$1
shift
seed=""
while [ $# -gt 0 ]; do
  case $1 in
    --seed)
      [ $# -ge 2 ] || usage
      seed=$2
      shift 2
      ;;
    *) usage ;;
  esac
done
[[ $seed =~ ^[0-9]+$ ]] || usage

sha=$(git rev-parse HEAD)
dirty=()
if [ -n "$(git status --porcelain)" ]; then dirty=(--dirty); fi
out_root=proof/out

dotnet build proof/runner/CustodyLog.Proof.csproj -c Release -nologo -v quiet -clp:NoSummary
runner=(dotnet proof/runner/bin/Release/net10.0/CustodyLog.Proof.dll)

if [ "$target" = all ]; then
  mapfile -t scenarios < <("${runner[@]}" list)
else
  scenarios=("$target")
fi

status=0
for scenario in "${scenarios[@]}"; do
  dir="$out_root/$sha/$scenario/$seed"
  args=(run "$scenario" --seed "$seed" --sha "$sha" --out-root "$out_root" "${dirty[@]}")
  set +e
  if command -v asciinema >/dev/null 2>&1; then
    mkdir -p "$dir"
    command=$(printf '%q ' "${runner[@]}" "${args[@]}" --recording cast.cast)
    asciinema rec --quiet --overwrite --return --window-size 120x40 \
      --title "custody-log proof: $scenario seed $seed" --command "$command" "$dir/cast.cast"
    rc=$?
    # Without a terminal asciinema records headless; replay the output so it shows in logs.
    if [ ! -t 1 ] && [ -f "$dir/cast.cast" ]; then asciinema convert -f txt "$dir/cast.cast" -; fi
  else
    "${runner[@]}" "${args[@]}" --note "asciinema not on PATH; recording skipped"
    rc=$?
  fi
  set -e
  if [ "$rc" -ne 0 ] && [ "$status" -eq 0 ]; then status=$rc; fi
done

exit "$status"
