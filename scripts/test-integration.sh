#!/usr/bin/env bash
# mise run test:integration [-- extra dotnet test args]
# Integration tests against real containers (needs Docker): CustodyLog.Integration.slnx only.
# A host-wide lock (HEAVY_LOCK) keeps container suites of parallel worktrees from overlapping.
set -euo pipefail
cd "$(dirname "$0")/.."

lock=${HEAVY_LOCK:-/tmp/engineer-portfolio-heavy.lock}
start=$(date +%s)
report() { echo "integration: wall time $(($(date +%s) - start)) s (including build and lock wait)"; }
trap report EXIT
flock "$lock" dotnet test --solution CustodyLog.Integration.slnx -c Release "$@"
