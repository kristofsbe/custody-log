# AGENTS.md

custody-log: a tamper-evident chain of custody for evidence items (.NET 10, EF Core, SQL Server, Azure Service Bus, Aspire).
Claim: only one eligible officer can accept a handover; the verifier locates the first damaged row, gap or broken link; detects truncation or a consistent rewrite when it conflicts with a signed checkpoint; entries after the last checkpoint are shown as unanchored.

- `mise run verify`: every gate (format, build with warnings as errors, tests, ast-grep rules and canaries, contract checks, gate and proof script tests, actionlint, zizmor, gitleaks). Must exit 0 before you push.
- `mise run proof <scenario...|all> --seed N`: writes `proof/out/<sha>/<scenario>/<seed>/summary.json` (+ `cast.cast`). New scenario: add it to `ScenarioCatalog` (covered paths, expected assertions) and `inventory.txt`.
- `mise run test:integration`: container tests (Docker), projects in `CustodyLog.Integration.slnx` only; `verify` builds them but never runs them (`scripts/check-structure.sh` keeps them out of `CustodyLog.slnx`).
- `mise run fmt`: format with CSharpier.
- `mise run aspire:run`: local stack (`dotnet run --project app/CustodyLog.AppHost`: SQL Server, Service Bus emulator, Azurite, provisioner, API, worker); the AppHost is only in `CustodyLog.AppHost.slnx`, never built by `verify` or CI.
- Done = `verify` green and the proof output of the touched scenarios attached to the PR.
- Stop when: the same check fails 3 times with no new hypothesis, or the next step needs a credential, a cloud deploy, or a new dependency without an ADR in `docs/decisions.md`. Write the question down and stop.
- If you were corrected, add a rule (`lint/rules/`) or a test, not a sentence here.
- `core/` is pure: only `System*` and `CustodyLog.Core*`, no file system, no package references (ArchUnitNET + ast-grep + `scripts/check-structure.sh`). Time comes from `TimeProvider`, randomness from a logged seed.
- Gated paths (`.github/`, `lint/`, `proof/`, `scripts/`, build and tool config, ...; table in `docs/decisions.md`) need the `gate-change` label.

Pointers for fast-moving APIs:
- Aspire 17: AppHost is `Microsoft.NET.Sdk` + `Aspire.Hosting.AppHost` 17.0.1 (no `Aspire.AppHost.Sdk`); `AddProject<T>` became `AddDotnetProject(name, path)` in `Aspire.Hosting.Dotnet`.
- Tests: xUnit v3 on Microsoft.Testing.Platform (`global.json` test runner); run with `dotnet test --solution CustodyLog.slnx`.
- EF Core 10, not 11 (11 is out but the stack is pinned to 10.0.x).
- The Azure Service Bus emulator has no reliable scheduled-message cancellation: the design never cancels; the expiry handler is idempotent.
