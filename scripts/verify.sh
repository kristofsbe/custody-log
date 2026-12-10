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

step "ast-grep rule tests (canaries for lint/rules)"
ast-grep test

step "ast-grep scan (repo must be clean)"
ast-grep scan

step "secret scan (gitleaks, full history)"
gitleaks git --no-banner --redact .

step "restore local .NET tools"
dotnet tool restore

step "format (CSharpier)"
dotnet csharpier check .

step "build (warnings are errors)"
dotnet build CustodyLog.slnx -c Release

step "tests (xUnit v3 on Microsoft.Testing.Platform, incl. ArchUnitNET canaries)"
dotnet test --solution CustodyLog.slnx -c Release --no-build

step "canary: BannedSymbols.txt"
bash scripts/canary-banned-api.sh

printf '\nverify: all gates passed\n'
