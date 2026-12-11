#!/usr/bin/env bash
# Scan canaries for lint/rules. `ast-grep test` ignores a rule's `files:` globs, so a rule whose globs
# point nowhere still passes its rule tests. Here every active rule needs a fixture tree in
# lint/canaries/scan/<rule-id>/, laid out like the repo (e.g. core/... for a core-only rule). The tree is
# copied into an empty temp root next to the real sgconfig.yml and lint/rules, and `ast-grep scan` must
# report that rule id on every fixture file.
set -euo pipefail
cd "$(dirname "$0")/.."

fail() {
  echo "scan canary FAILED: $*"
  exit 1
}

# The scan runs outside the repo, where mise shims cannot resolve the pinned version.
sg=$(mise which ast-grep 2>/dev/null || command -v ast-grep) || fail "ast-grep not found"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

cp sgconfig.yml "$tmp/"
mkdir -p "$tmp/lint"
cp -R lint/rules "$tmp/lint/rules"

mapfile -t rule_files < <(find lint/rules -name '*.yml' -type f | sort)
[ "${#rule_files[@]}" -gt 0 ] || fail "no rules in lint/rules"

declare -a expected=()
for rule_file in "${rule_files[@]}"; do
  id=$(sed -nE 's/^id:[[:space:]]*([^[:space:]#]+).*/\1/p' "$rule_file" | head -n 1)
  [ -n "$id" ] || fail "$rule_file has no id"
  fixtures="lint/canaries/scan/$id"
  [ -d "$fixtures" ] || fail "rule $id has no negative fixture: create $fixtures/<path matching its files: globs>"
  mapfile -t files < <(cd "$fixtures" && find . -type f -name '*.cs' | sed 's|^\./||' | sort)
  [ "${#files[@]}" -gt 0 ] || fail "rule $id: $fixtures has no .cs fixture"
  for f in "${files[@]}"; do
    [ ! -e "$tmp/$f" ] || fail "fixture path $f is used by two rules; give each rule its own path"
    mkdir -p "$(dirname "$tmp/$f")"
    cp "$fixtures/$f" "$tmp/$f"
    expected+=("$id"$'\t'"$f")
  done
done

# Unexpected fixture directories (rule renamed or removed) are a mistake too.
for dir in lint/canaries/scan/*/; do
  id=$(basename "$dir")
  [ -f "lint/rules/$id.yml" ] || fail "lint/canaries/scan/$id has no rule lint/rules/$id.yml"
done

mapfile -t scan_files < <(cd "$tmp" && find . -type f -name '*.cs' -not -path './lint/*' | sed 's|^\./||' | sort)
# Exit code 1 means "error-level findings", which is the point here; anything else is a failure.
set +e
json=$(cd "$tmp" && "$sg" scan --json=compact "${scan_files[@]}" 2>"$tmp/scan.err")
rc=$?
set -e
if [ "$rc" -gt 1 ]; then
  cat "$tmp/scan.err"
  fail "ast-grep scan exited $rc"
fi
reported=$(jq -r '.[] | "\(.ruleId)\t\(.file)"' <<<"$json" | sort -u) || fail "cannot parse ast-grep output"

missing=0
for row in "${expected[@]}"; do
  if grep -qxF "$row" <<<"$reported"; then
    echo "ok: ${row%%$'\t'*} reported on ${row#*$'\t'}"
  else
    echo "MISSING: ${row%%$'\t'*} not reported on ${row#*$'\t'}"
    missing=1
  fi
done
[ "$missing" -eq 0 ] || fail "a rule did not fire on its fixture (check its files:/ignores: globs)"

echo "scan canary ok: ${#rule_files[@]} rules, each reported on its fixture at a real path"
