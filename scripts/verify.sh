#!/usr/bin/env bash
# All gates. Run through `mise run verify`; exits non-zero on the first failure.
set -euo pipefail
cd "$(dirname "$0")/.."

step() { printf '\n==> %s\n' "$*"; }

step "workflow lint (actionlint, runs shellcheck on run: blocks)"
actionlint

step "script lint (shellcheck)"
shellcheck scripts/*.sh

step "workflow security (zizmor)"
zizmor --offline .github/workflows

step "no swallowed teardown errors (no '|| true' / '|| :' on cleanup commands)"
teardown='(\brm\b|\bdown\b|\bstop\b|\bkill\b|dispose|cleanup|teardown|docker|podman|compose)[^#]*\|\|[[:space:]]*(true|:)([[:space:];)]|$)'
if grep -nE "$teardown" scripts/*.sh mise.toml .github/workflows/*.yml; then
  echo "teardown errors must fail the run; remove the '|| true'"
  exit 1
fi

step "gate-guard path and label logic (stub gh)"
bash scripts/test-gate-guard.sh

step "ast-grep rule tests (canaries for lint/rules)"
ast-grep test

step "ast-grep scan (tracked files passed explicitly, so ignore files cannot hide code; repo must be clean)"
scan_list=$(git ls-files --cached --others --exclude-standard -- ':!:lint/canaries/scan/**')
mapfile -t scan_candidates <<<"$scan_list"
scan_files=()
for f in "${scan_candidates[@]}"; do
  if [ -f "$f" ]; then scan_files+=("$f"); fi
done
[ "${#scan_files[@]}" -gt 0 ] || {
  echo "no files to scan"
  exit 1
}
ast-grep scan "${scan_files[@]}"

step "ast-grep scan canaries (every rule fires on a fixture at a path its files: globs match)"
bash scripts/canary-ast-grep-scan.sh

step "contract: ledger encoding vectors match the Python reference"
python3 -I contracts/reference/ledger_ref.py --check

step "contract: OpenAPI lint (Redocly CLI, pinned in mise)"
redocly lint --config contracts/redocly.yaml contracts/openapi.yaml

step "secret scan (gitleaks, full history)"
gitleaks git --no-banner --redact .

step "restore local .NET tools"
dotnet tool restore

step "format (CSharpier)"
dotnet csharpier check .

step "build (warnings are errors)"
dotnet build CustodyLog.slnx -c Release

step "build integration tests (warnings are errors; run by mise run test:integration, not here)"
dotnet build CustodyLog.Integration.slnx -c Release

step "tests (xUnit v3 on Microsoft.Testing.Platform, incl. ArchUnitNET canaries)"
dotnet test --solution CustodyLog.slnx -c Release --no-build

step "structure: core references allowlist, solution membership, proof inventory"
bash scripts/check-structure.sh

step "canary: BannedSymbols.txt"
bash scripts/canary-banned-api.sh

step "proof runner fails closed (fake runner + lint/canaries/Proof)"
bash scripts/test-proof.sh

step "PR proof selection"
bash scripts/test-proof-select.sh

step "proof pack refuses incomplete or failed proof"
bash scripts/test-proof-pack.sh

step "mutation gate: critical mutants and score floor (fake Stryker reports)"
bash scripts/test-critical-mutants.sh

printf '\nverify: all gates passed\n'
