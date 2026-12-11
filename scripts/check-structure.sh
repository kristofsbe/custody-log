#!/usr/bin/env bash
# Structural checks. Run by verify after the solution build.
#  1. core/**/*.csproj references nothing but an explicit allowlist (evaluated items, so references
#     added through Directory.Build.props or imports count too).
#  2. CustodyLog.slnx contains the core, core test and architecture test projects (a project dropped
#     from the solution would silently skip its tests).
#  3. Test projects that use the container fixtures are in CustodyLog.Integration.slnx, not CustodyLog.slnx.
#  4. The proof runner catalog lists exactly the scenarios in proof/scenarios/inventory.txt.
set -euo pipefail
cd "$(dirname "$0")/.."

failures=0
problem() {
  echo "  FAIL: $*"
  failures=$((failures + 1))
}

echo "core project references (allowlist)"
# Analyzers arrive as GlobalPackageReference (Directory.Packages.props); the SDK adds Microsoft.NETCore.App.
allowed_packages="Microsoft.CodeAnalysis.BannedApiAnalyzers"
allowed_frameworks="Microsoft.NETCore.App"
projects=$(find core -name '*.csproj' -not -path '*/bin/*' -not -path '*/obj/*' | sort)
[ -n "$projects" ] || problem "no core/**/*.csproj found"
for proj in $projects; do
  before=$failures
  items=$(dotnet msbuild "$proj" -p:Configuration=Release -getItem:PackageReference -getItem:ProjectReference \
    -getItem:FrameworkReference -getItem:Reference -getItem:PackageDownload) || {
    problem "$proj: msbuild evaluation failed"
    continue
  }
  rows=$(jq -r '.Items | to_entries[] | .key as $k | .value[] | "\($k)\t\(.Identity)"' <<<"$items") || {
    problem "$proj: cannot parse msbuild items"
    continue
  }
  while IFS=$'\t' read -r kind identity; do
    [ -n "$kind" ] || continue
    case $kind in
      PackageReference) grep -qxF -- "$identity" <<<"$allowed_packages" || problem "$proj: PackageReference $identity" ;;
      FrameworkReference) grep -qxF -- "$identity" <<<"$allowed_frameworks" || problem "$proj: FrameworkReference $identity" ;;
      ProjectReference)
        target=$(realpath -m "$(dirname "$proj")/${identity//\\//}")
        [[ $target == "$PWD/core/"* ]] || problem "$proj: ProjectReference outside core/: $identity"
        ;;
      *) problem "$proj: $kind $identity" ;;
    esac
  done <<<"$rows"
  [ "$failures" -ne "$before" ] || echo "  ok: $proj"
done

echo "solution membership"
for required in core/CustodyLog.Core/CustodyLog.Core.csproj \
  tests/CustodyLog.Core.Tests/CustodyLog.Core.Tests.csproj \
  tests/CustodyLog.Architecture.Tests/CustodyLog.Architecture.Tests.csproj; do
  if grep -qE "<Project Path=\"${required//./\\.}\"" CustodyLog.slnx; then
    echo "  ok: $required"
  else
    problem "CustodyLog.slnx does not contain $required"
  fi
done

echo "container tests only in CustodyLog.Integration.slnx"
# A test project that uses the container fixtures needs Docker: it must run in test:integration,
# never in verify's dotnet test (CustodyLog.slnx).
container_tests=$(grep -lE 'CustodyLog\.Testing\.csproj' tests/*/*.csproj | sort)
[ -n "$container_tests" ] || problem "no test project references tests/CustodyLog.Testing"
for proj in $container_tests; do
  pattern="<Project Path=\"${proj//./\\.}\""
  if grep -qE "$pattern" CustodyLog.slnx; then
    problem "$proj uses containers but is in CustodyLog.slnx"
  elif ! grep -qE "$pattern" CustodyLog.Integration.slnx; then
    problem "$proj uses containers but is not in CustodyLog.Integration.slnx"
  else
    echo "  ok: $proj"
  fi
done

echo "proof inventory equals runner catalog"
runner=proof/runner/bin/Release/net10.0/CustodyLog.Proof.dll
[ -f "$runner" ] || problem "$runner not built (run the solution build first)"
if [ -f "$runner" ]; then
  catalog=$(dotnet "$runner" list) || problem "runner list exited non-zero"
  inventory=$(sed -E 's/#.*//; s/[[:space:]]+//g; /^$/d' proof/scenarios/inventory.txt)
  [ -n "$inventory" ] || problem "proof/scenarios/inventory.txt lists no scenarios"
  dupes=$(sort <<<"$inventory" | uniq -d)
  [ -z "$dupes" ] || problem "duplicate names in inventory.txt: $dupes"
  if [ "$(sort -u <<<"$inventory")" = "$(sort -u <<<"${catalog:-}")" ]; then
    echo "  ok: $(tr '\n' ' ' <<<"$inventory")"
  else
    problem "inventory.txt [$(sort <<<"$inventory" | tr '\n' ' ')] != runner catalog [$(sort <<<"${catalog:-}" | tr '\n' ' ')]"
  fi
fi

if [ "$failures" -ne 0 ]; then
  echo "check-structure FAILED: $failures problem(s)"
  exit 1
fi
echo "check-structure ok"
