#!/usr/bin/env bash
# Tests scripts/proof-select.sh against a throwaway git repo and a fake runner catalog. Run by verify.
set -euo pipefail
cd "$(dirname "$0")/.."

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
repo=$tmp/repo
failures=0

g() { git -C "$repo" -c user.name=proof-select-test -c user.email=test@example.invalid -c commit.gpgsign=false "$@"; }

mkdir -p "$repo/scripts" "$repo/proof/scenarios" "$repo/docs" "$repo/contracts/foo" "$repo/core" "$repo/other"
cp scripts/proof-select.sh "$repo/scripts/"
printf 'smoke\nfoo\nbar\n' >"$repo/proof/scenarios/inventory.txt"
echo a >"$repo/docs/a.md"
echo a >"$repo/contracts/foo/a.txt"
echo a >"$repo/contracts/bar.txt"
echo a >"$repo/core/x.cs"
echo a >"$repo/other/y.txt"
g init -q -b main
g add -A
g commit -qm base
base=$(g rev-parse HEAD)

catalog='{"selectsAll":["core/","proof/runner/","proof/scenarios/inventory.txt"],"selectsNone":["docs/"],
  "scenarios":[{"name":"smoke","covers":["proof/scenarios/Smoke.cs"],"assertions":["x"]},
               {"name":"foo","covers":["contracts/foo/"],"assertions":["x"]},
               {"name":"bar","covers":["contracts/bar.txt"],"assertions":["x"]}]}'
without_bar=$(jq -c 'del(.scenarios[] | select(.name == "bar"))' <<<"$catalog")
cat >"$tmp/fake-runner.sh" <<'FAKE'
#!/usr/bin/env bash
[ "$1" = catalog ] && printf '%s\n' "$FAKE_CATALOG"
FAKE

# check <label> <want stdout | exit:N> <stderr substring or -> <change snippet run in the repo> [VAR=value...]
check() {
  local label=$1 want=$2 note=$3 change=$4 out rc
  shift 4
  g checkout -q --detach "$base"
  (cd "$repo" && eval "$change")
  g add -A
  g commit -q --allow-empty -m change
  set +e
  out=$(env FAKE_CATALOG="$catalog" PROOF_RUNNER="bash $tmp/fake-runner.sh" GATE_CHANGE=0 "$@" \
    bash "$repo/scripts/proof-select.sh" "${BASE_OVERRIDE:-$base}" 2>"$tmp/err")
  rc=$?
  set -e
  local got="$out"
  [ "$rc" -eq 0 ] || got="exit:$rc"
  if [ "$got" = "$want" ] && { [ "$note" = - ] || grep -qF -- "$note" "$tmp/err"; }; then
    echo "ok   $label -> $got"
  else
    echo "FAIL $label: wanted '$want'${note:+ with \"$note\"}, got '$got'. stderr:"
    sed 's/^/     | /' "$tmp/err"
    failures=$((failures + 1))
  fi
}

check "docs only" smoke "selecting smoke" 'echo b >>docs/a.md'
check "no changes" smoke "selecting smoke" ':'
check "scenario prefix" foo - 'echo b >>contracts/foo/a.txt'
check "two scenarios" "bar foo" - 'echo b >>contracts/foo/a.txt; echo b >>contracts/bar.txt'
check "file prefix is exact" all "ambiguous" 'echo b >contracts/bar.txt.orig'
check "shared code" all "shared code" 'echo b >>core/x.cs'
check "unmapped path" all "ambiguous" 'echo b >>other/y.txt'
check "rename, old side covered" foo "contracts/foo/a.txt is covered" 'git mv contracts/foo/a.txt docs/moved.txt'
check "rename, new side covered" foo "contracts/foo/moved.md is covered" 'git mv docs/a.md contracts/foo/moved.md'
check "deletion" foo - 'git rm -q contracts/foo/a.txt'
check "scenario removed, no label" exit:1 "missing at HEAD: bar" 'echo b >>docs/a.md' FAKE_CATALOG="$without_bar"
check "scenario removed, gate-change" smoke "removed with the gate-change label" 'echo b >>docs/a.md' \
  FAKE_CATALOG="$without_bar" GATE_CHANGE=1
check "empty catalog" exit:1 "lists no scenarios" ':' FAKE_CATALOG='{"scenarios":[]}'
BASE_OVERRIDE=0000000000000000000000000000000000000000 check "unknown base" exit:1 "not a known commit" ':'

if [ "$failures" -ne 0 ]; then
  echo "test-proof-select FAILED: $failures case(s)"
  exit 1
fi
echo "test-proof-select ok"
