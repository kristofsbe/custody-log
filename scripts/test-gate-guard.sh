#!/usr/bin/env bash
# Tests gate-guard's path and label logic locally. Run by verify.
# Takes the `run:` script from .github/workflows/gate-guard.yml unchanged and runs it with a stub `gh`
# that serves canned PR file lists and labels (applying the workflow's own --jq filters).
set -euo pipefail
cd "$(dirname "$0")/.."

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failures=0

python3 -I - .github/workflows/gate-guard.yml >"$tmp/guard.sh" <<'PY'
import sys

lines = open(sys.argv[1], encoding="utf-8").read().splitlines()
starts = [i for i, line in enumerate(lines) if line.strip() == "run: |"]
if len(starts) != 1:
    sys.exit(f"expected exactly one 'run: |' block in {sys.argv[1]}, found {len(starts)}")
start = starts[0]
indent = len(lines[start]) - len(lines[start].lstrip())
body = []
for line in lines[start + 1 :]:
    if line.strip() and len(line) - len(line.lstrip()) <= indent:
        break
    body.append(line)
width = min(len(line) - len(line.lstrip()) for line in body if line.strip())
print("\n".join(line[width:] for line in body))
PY
grep -q "gates=" "$tmp/guard.sh" || {
  echo "test-gate-guard FAILED: could not extract the gate-guard script"
  exit 1
}

mkdir -p "$tmp/bin"
cat >"$tmp/bin/gh" <<'STUB'
#!/usr/bin/env bash
# Stub for `gh api [--paginate] <path> [--jq <filter>]`.
set -euo pipefail
filter=.
path=""
while [ $# -gt 0 ]; do
  case $1 in
    api | --paginate) shift ;;
    --jq) filter=$2; shift 2 ;;
    *) path=$1; shift ;;
  esac
done
case $path in
  repos/test/repo/pulls/7/files) data=$STUB_FILES ;;
  repos/test/repo/pulls/7) data=$(jq '{changed_files: (length + (env.STUB_EXTRA // "0" | tonumber))}' <<<"$STUB_FILES") ;;
  repos/test/repo/issues/7/labels) data=$STUB_LABELS ;;
  *) echo "stub gh: unexpected path $path" >&2; exit 9 ;;
esac
jq -r "$filter" <<<"$data"
STUB
chmod +x "$tmp/bin/gh"

no_label='[]'
label='[{"name":"gate-change"}]'

# run_guard <files json> <labels json> [VAR=value...]; sets rc and out
run_guard() {
  local files=$1 labels=$2
  shift 2
  set +e
  out=$(env PATH="$tmp/bin:$PATH" GH_TOKEN=stub REPO=test/repo PR=7 STUB_FILES="$files" STUB_LABELS="$labels" "$@" \
    bash "$tmp/guard.sh" 2>&1)
  rc=$?
  set -e
}

# expect <label> <want exit> <files json> <labels json> [VAR=value...]
expect() {
  local name=$1 want=$2
  shift 2
  run_guard "$@"
  if [ "$rc" -eq "$want" ]; then
    echo "ok   exit $rc  $name"
  else
    echo "FAIL $name: wanted exit $want, got $rc. Output:"
    mapfile -t lines <<<"$out"
    printf '     | %s\n' "${lines[@]}"
    failures=$((failures + 1))
  fi
}

files_json() { jq -nc '$ARGS.positional | map({filename: .})' --args "$@"; }

echo "== cases"
expect "gated path, no label" 1 "$(files_json lint/rules/001-core-no-infrastructure-using.yml)" "$no_label"
expect "gated path, gate-change label" 0 "$(files_json lint/rules/001-core-no-infrastructure-using.yml)" "$label"
expect "gated path, other labels only" 1 "$(files_json scripts/verify.sh)" '[{"name":"not-gate-change"},{"name":"docs"}]'
expect "only ungated paths" 0 "$(files_json core/CustodyLog.Core/Hex.cs docs/decisions.md)" "$no_label"
expect "rename whose old path is gated, no label" 1 \
  '[{"filename":"docs/moved.yml","previous_filename":"lint/rules/002-no-sync-over-async.yml"}]' "$no_label"
expect "rename whose new path is gated, no label" 1 \
  '[{"filename":"proof/scenarios/New.cs","previous_filename":"docs/old.cs"}]' "$no_label"
expect "file list incomplete (API cap)" 1 "$(files_json docs/a.md)" "$label" STUB_EXTRA=1

echo "== every path below must be gated (exit 1 without the label)"
gated=(
  .github/workflows/ci.yml
  .github/workflows/gate-guard.yml
  .config/dotnet-tools.json
  .mise.toml
  mise.toml
  mise.local.toml
  .tool-versions
  gates/anything.txt
  lint/rules/001-core-no-infrastructure-using.yml
  lint/canaries/CoreBoundary/ForbiddenDependencies.cs
  proof/runner/Program.cs
  proof/scenarios/inventory.txt
  proof/helpers/Fixture.cs
  scripts/proof.sh
  scripts/any-new-script.sh
  sgconfig.yml
  tests/CustodyLog.Architecture.Tests/CoreBoundary.cs
  global.json
  tools/global.json
  Directory.Build.props
  core/Directory.Build.props
  adapters/x/Directory.Build.targets
  Directory.Build.rsp
  .editorconfig
  core/CustodyLog.Core/.editorconfig
  nuget.config
  adapters/NuGet.Config
  .gitleaks.toml
  .gitleaksignore
  .csharpierignore
  .csharpierrc.yaml
  core/stryker-config.json
  BannedSymbols.txt
  core/BannedSymbols.txt
  CustodyLog.slnx
  CustodyLog.Core.slnf
  other/Legacy.sln
  contracts/redocly.yaml
  contracts/.redocly.lint-ignore.yaml
)
for path in "${gated[@]}"; do
  run_guard "$(files_json "$path")" "$no_label"
  if [ "$rc" -eq 1 ] && grep -qxF -- "$path" <<<"$out"; then
    echo "ok   gated    $path"
  else
    echo "FAIL $path should be gated (exit $rc)"
    failures=$((failures + 1))
  fi
done

echo "== every path below must stay ungated (exit 0 without the label)"
ungated=(
  Directory.Packages.props
  core/CustodyLog.Core/packages.lock.json
  package.json
  package-lock.json
  core/CustodyLog.Core/Hex.cs
  core/CustodyLog.Core/CustodyLog.Core.csproj
  adapters/CustodyLog.Sql/Store.cs
  tests/CustodyLog.Core.Tests/HexTests.cs
  tests/CustodyLog.Testing/Containers.cs
  contracts/openapi.yaml
  docs/decisions.md
  AGENTS.md
  README.md
  notproof/x.cs
  myscripts/x.sh
)
for path in "${ungated[@]}"; do
  run_guard "$(files_json "$path")" "$no_label"
  if [ "$rc" -eq 0 ]; then
    echo "ok   ungated  $path"
  else
    echo "FAIL $path should not be gated (exit $rc)"
    failures=$((failures + 1))
  fi
done

if [ "$failures" -ne 0 ]; then
  echo "test-gate-guard FAILED: $failures case(s)"
  exit 1
fi
echo "test-gate-guard ok"
