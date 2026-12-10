#!/usr/bin/env bash
# The banned-API canary must FAIL to build with RS0030 on exactly the lines marked `// RS0030`,
# one marked line per entry in BannedSymbols.txt, and no other error. So no ban passes vacuously,
# a ban cannot be dropped silently, and a new ban needs a canary line.
set -euo pipefail
cd "$(dirname "$0")/.."

project=lint/canaries/BannedApi/CustodyLog.Canary.BannedApi.csproj
source_file=lint/canaries/BannedApi/UsesBannedSymbols.cs

entries=$(grep -cvE '^\s*(#|$)' BannedSymbols.txt || true)
marked=$(grep -nE '// RS0030$' "$source_file" | cut -d: -f1 | sort -n | tr '\n' ' ' || true)
marked_count=$(wc -w <<<"$marked")

fail() {
  echo "canary FAILED: $*"
  exit 1
}

[ "$entries" -gt 0 ] || fail "BannedSymbols.txt has no entries"
[ "$marked_count" -eq "$entries" ] ||
  fail "BannedSymbols.txt has $entries entries but $source_file marks $marked_count lines with // RS0030"

set +e
output=$(dotnet build "$project" -c Release --no-incremental 2>&1)
status=$?
set -e

[ "$status" -ne 0 ] || fail "$project built successfully; BannedSymbols.txt is not enforced"

other=$(grep -oE 'error [A-Z]+[0-9]+' <<<"$output" | grep -v 'RS0030' | sort -u || true)
[ -z "$other" ] || fail "build failed for another reason: $other"

# MSBuild prints each error twice (inline and in the summary); compare distinct line numbers.
reported=$(grep -oE 'UsesBannedSymbols\.cs\([0-9]+,[0-9]+\): error RS0030' <<<"$output" |
  sed -E 's/.*\(([0-9]+),.*/\1/' | sort -nu | tr '\n' ' ' || true)

if [ "$reported" != "$marked" ]; then
  grep -E 'error RS0030' <<<"$output" | sort -u || true
  fail "RS0030 reported on lines [${reported% }], expected the marked lines [${marked% }]"
fi

echo "canary ok: build failed with RS0030 on all $entries marked lines (one per banned symbol)"
