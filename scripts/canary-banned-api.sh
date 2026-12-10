#!/usr/bin/env bash
# The banned-API canary must FAIL to build, with exactly one RS0030 per entry in BannedSymbols.txt
# and no other error, so no ban can pass vacuously.
set -euo pipefail
cd "$(dirname "$0")/.."

project=lint/canaries/BannedApi/CustodyLog.Canary.BannedApi.csproj
expected=$(grep -cvE '^\s*(#|$)' BannedSymbols.txt)

set +e
output=$(dotnet build "$project" -c Release --no-incremental 2>&1)
status=$?
set -e

if [ "$status" -eq 0 ]; then
  echo "canary FAILED: $project built successfully; BannedSymbols.txt is not enforced"
  exit 1
fi

# Errors are printed twice by MSBuild (inline and in the summary); count distinct locations.
rs0030=$(grep -oE '[A-Za-z]+\.cs\([0-9]+,[0-9]+\): error RS0030' <<<"$output" | sort -u | wc -l)
other=$(grep -oE 'error [A-Z]+[0-9]+' <<<"$output" | grep -v 'RS0030' | sort -u || true)

if [ -n "$other" ]; then
  echo "canary FAILED: build failed for another reason:"
  echo "$other"
  exit 1
fi

if [ "$rs0030" -ne "$expected" ]; then
  echo "canary FAILED: expected $expected RS0030 errors (one per BannedSymbols.txt entry), got $rs0030"
  grep -E 'error RS0030' <<<"$output" | sort -u
  exit 1
fi

echo "canary ok: build failed with $rs0030 RS0030 errors, one per banned symbol"
