# Custody Log test results

The [v0.1.1 release](https://github.com/kristofsbe/custody-log/releases/tag/v0.1.1) passed **28 checks across six scenarios**. The [release archive](https://github.com/kristofsbe/custody-log/releases/download/v0.1.1/proof-pack-v0.1.1.zip) contains the CI results for commit `750bd9a`.

To follow a handover, start with `double-accept/1/cast.cast` under the commit directory. The first run shows two clerks trying to accept a laptop. The second runs the same check under heavier contention with a different item. For an audit, look at `tamper-edit/1/summary.json` and compare the verifier’s output with the row changed in SQL.

## How verification works

The proof runner (`scripts/proof.sh`) fails closed. Before running a scenario, it deletes any previous output for that commit SHA, scenario, and seed, then passes a fresh random run ID. A run passes only if `summary.json` exists after teardown and matches the run ID, commit SHA, scenario name, seed, `completed: true`, `passed: true`, and every assertion declared in `proof/scenarios/ScenarioCatalog.cs`. Cleanup exceptions are recorded as failed assertions.

Inside `proof-pack-v0.1.1.zip`:

- `index.json` — top-level pass/fail summary, assertion counts, container image digests, test totals, and mutation totals.
- `<sha>/<scenario>/1/` — `summary.json`, terminal recording (`cast.cast`), container logs (`containers.log` for container scenarios), and `trace.json` (for `trace`).
- `<sha>/tests/{unit,integration}/` — xUnit v3 TRX reports per test project.
- `<sha>/mutation/` — Stryker.NET JSON, HTML, and Markdown mutation reports for `core/`.

## Proof scenarios

Each container scenario starts isolated instances of SQL Server 2022 CU28, the Azure Service Bus emulator 2.0.1, and Azurite 3.38.0 (all pinned by digest) on unique ports and networks, runs the HTTP API, worker, and `custody` CLI through their public interfaces, and checks results against an independent oracle (plain SQL over a verifier connection or raw blob listing).

| Scenario | What it proves | Independent oracle | v0.1.1 result |
|---|---|---|---|
| `double-accept` | Two clerks submit the same laptop handover. One gets `200 OK`, the other `409 already-resolved`. A separate phone handover repeats the check with eight clerks. | Plain SQL count of `HandoverAccepted` rows; `custody verify` exits 0 | Passed (5/5 assertions) |
| `tamper-edit` | The append-only trigger blocks an `sa` edit (error 51000); with the trigger disabled the edit succeeds, and `custody verify` reports `content-changed at seq N` and marks the checkpoint above it `unverifiable` (exit 1); with automatic signing on and one more append, the checkpoint job refuses and no checkpoint above the damage is written | Checkpoint blobs listed from storage + spec section 9 expected lines | Passed (5/5 assertions) |
| `tamper-rewrite` | `sa` deletes entries from a seeded seq onward and writes a contiguous, correctly linked replacement chain; `custody verify` reports `checkpoint-mismatch at seq M` and the unanchored range (exit 1) | Plain SQL continuity/link check + checkpoint blobs + spec section 9 expected lines | Passed (3/3 assertions) |
| `expiry` | An unaccepted handover expires at or after its 30 s contract minimum via a scheduled message (`HandoverExpired` by `system:expiry`), leaving custody with the sender; an accepted handover's scheduled message is a no-op | Per-message worker outcomes (`Expired`/`NoOp`), empty dead-letter subqueue, plain SQL ledger query, `custody verify` exits 0 | Passed (6/6 assertions) |
| `trace` | One accept request produces a single OpenTelemetry trace linking the caller, API server span (`POST /handovers/{handoverId:guid}/accept`), `handover.accept`, and SQL client spans, exported to `trace.json` | Span tree and attribute assertions (9 spans written in v0.1.1) | Passed (5/5 assertions) |
| `smoke` | Core reproduces reference encoding bytes, the 10-entry golden chain head hash, intact verification with unanchored tail, and seeded actor-edit detection | `contracts/ledger-vectors.json` (from the Python reference) | Passed (4/4 assertions) |

Pinned container digests recorded in `index.json` for `v0.1.1`:

- Database: `mcr.microsoft.com/mssql/server:2022-CU28-GDR1-ubuntu-22.04@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff`
- Broker: `mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1@sha256:5a96d893b245031740f7d46e0fe5ff282d24b78c4b7d761dd57590f3f010a9b3`
- Blob store: `mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec`

## Automated test suites

All counts below match the TRX reports inside `proof-pack-v0.1.1.zip`.

| Suite | Passed / Total | Coverage |
|---|---|---|
| `CustodyLog.Core.Tests` (unit & property) | 228 / 228 | Codec, canonical JSON, verifier, checkpoints, handover rules, reference vectors |
| `CustodyLog.Adapters.Signing.Tests` (unit) | 40 / 40 | Shared signer contract suite against local ECDSA and fake managed-key signers, key URI and credential helpers |
| `CustodyLog.Adapters.Tests` (unit) | 29 / 29 | Broker and blob client selection (connection string vs. token credential), managed-identity SQL user script |
| `CustodyLog.Architecture.Tests` (unit) | 28 / 28 | Core dependency allowlist, file-system ban, and canary fixtures |
| **Unit & property subtotal (`mise run verify`)** | **325 / 325** | Runs without Docker |
| `CustodyLog.Adapters.Sql.Tests` (integration) | 57 / 57 | DB permissions, triggers, chain constraints, migrations, handovers, snapshot reads |
| `CustodyLog.Cli.Tests` (integration) | 35 / 35 | `custody verify`, `checkpoint`, `keygen`; 10 end-to-end tamper cases, pre-sign verification refusals, and exit-2 error paths |
| `CustodyLog.Api.Tests` (integration) | 21 / 21 | Concurrency (including deterministic accept barrier), expiry, handover API rules, OpenAPI conformance, seeded chain property |
| `CustodyLog.Worker.Tests` (integration) | 7 / 7 | Outbox dispatch, scheduled expiry consumer, lost-message recovery pass, checkpoint scheduler |
| **Integration subtotal (`mise run test:integration`)** | **120 / 120** | Runs against real SQL Server, Service Bus emulator, and Azurite containers |

**Notable test details:**

- **Property testing (`CustodyLog.Core.Tests`):** Pure properties run 10,000 iterations per seed, adversarial multi-fault verifier properties run 5,000 per seed, and ECDSA checkpoint properties run 1,000 per seed, each across 2 fixed seeds (`1`, `20261211`) plus 1 logged random seed.
- **Stress test ([ConcurrentAcceptTests](../tests/CustodyLog.Api.Tests/ConcurrentAcceptTests.cs)).** To force contention on SQL Server, 16 eligible callers attempt to accept the same handover in each of five seeded rounds. Every round yields one `200 OK`, fifteen `409 already-resolved`, one `HandoverAccepted` ledger row, and the winning caller as holder.
- **API sequence property (`ChainPropertyTests`):** 30 runs of 20 random API operations across callers (including case-differing identities) check that every accepted write appends one entry with the JWT `sub` as actor and keeps the ledger valid.
- **Reference vectors (`contracts/ledger-vectors.json`):** Generated by the independent Python implementation (`contracts/reference/ledger_ref.py`) and verified in CI (`--check`). Contains 15 entry vectors, a 10-entry interleaved chain, 2 checkpoint vectors, 15 verifier cases (3 valid, 12 tamper), 27 invalid decode cases, 9 invalid encode cases, and 11 non-canonical payload JSON cases.

## Mutation testing

Stryker.NET 5.2.0 runs against `core/CustodyLog.Core` in the release workflow and the manual `mutation` workflow (`CUSTODY_PROPERTY_MAX_RUNS=300`, `CUSTODY_PROPERTY_SEED=42`).

- **v0.1.1 score:** **93.71%** (846 killed, 3 timeouts, 57 survived, 0 no coverage; 849 detected of 906 valid mutants).
- **Gate (`scripts/check-critical-mutants.sh`):** Fails if the score drops below **90%** or if any of the **21** critical mutant entries in [gates/critical-mutants.json](../gates/critical-mutants.json) is missing or survives. All 21 were killed in `v0.1.1` (covering gap detection, duplicate-seq checks, `prevHash` comparison, stored-vs-recomputed hash checks, checkpoint anchoring, field byte limits, UTF-8 key order, canonical JSON escaping, the overdue `>=` boundary, sender ineligibility, and the pending-status guard).
- Accepted survivors and their reasons are documented in [gates/critical-mutants.md](../gates/critical-mutants.md).

## Reproducing locally

Requirements: Linux x86-64, Docker, and [mise](https://mise.jdx.dev).

```bash
mise install
mise run verify
mise run test:integration
mise run proof all --seed 1
mise run proof:pack --run-tests
```
