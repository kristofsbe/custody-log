# custody-log

A tamper-evident chain-of-custody ledger for police evidence items. Built with .NET 10, EF Core, SQL Server, Azure Service Bus scheduled messages, ES256 signed checkpoints in Azure Blob Storage, and Aspire for local orchestration.

![custody-log animated walkthrough: hash-linked custody chain, 16-officer concurrent accept race, database-admin tamper detection, and v0.1.1 proof numbers](docs/media/demo.gif)

[Watch as MP4 (30 fps)](docs/media/demo.mp4)

**v0.1.1 numbers** (from CI-built artifacts in `proof-pack-v0.1.1.zip`):

- 16 officers accept the same handover at the same moment: 1 gets `200 OK`, 15 get `409 already-resolved` (5 seeded rounds on real SQL Server).
- 12 tamper cases in the verifier reference vectors and 10 end-to-end tamper cases against real SQL Server and Azurite (edited payload, non-canonical JSON, case-only actor change, forged hashes, deleted row, truncated tail, consistent rewrite, edited checkpoint, untrusted key), each reported with the exact output lines from the spec.
- 325 unit and property tests, 120 real-container integration tests, and 6 proof scenarios (28 of 28 assertions passed).
- 93.71% mutation score on `core/`; all 21 critical mutants in `gates/critical-mutants.json` are killed.

## Claims and proof

**Core claims:**

1. Only one eligible officer can accept a handover, and each item has at most one pending handover request at a time.
2. An unaccepted handover expires automatically at or after `expiresAt` through a scheduled message, without racing an accept; custody stays with the sender.
3. `custody verify` locates the first damaged row, gap, non-canonical payload, or broken link, and detects truncation or a consistent rewrite when it conflicts with a signed external checkpoint. Entries after the last matching checkpoint are listed as unanchored.

**Reviewer checklist:**

- [x] Single-winner concurrent accept: `ConcurrentAcceptTests` (16 parallel callers, 5 rounds) and the `double-accept` proof scenario (2 and 8 callers).
- [x] In-place edit, deletion, and forged-link location: `tamper-edit` proof scenario, `VerifyTamperTests`, 12 verifier tamper vectors, and property tests.
- [x] Truncation and consistent rewrite detection: `tamper-rewrite` proof scenario, `VerifyTamperTests`, and `ChainVerifier`.
- [x] Scheduled expiry with idempotent delivery: `expiry` proof scenario, `WorkerTests`, and `ExpiryTests`.
- [x] End-to-end distributed trace: `trace` proof scenario exports `trace.json` across HTTP, `handover.accept`, and SQL spans.
- [x] Independent encoding oracle: Python reference (`contracts/reference/ledger_ref.py`) matches C# byte for byte (`smoke` scenario and `VectorTests`).
- [x] Pure core boundary and append-only checks: ArchUnitNET, ast-grep rules 001 to 003, `scripts/check-structure.sh`, and the Stryker.NET critical mutant gate.

Detailed numbers and test breakdowns are in [docs/proof.md](docs/proof.md). Every [release](https://github.com/kristofsbe/custody-log/releases) attaches `proof-pack-<tag>.zip` with scenario summaries, terminal recordings (`cast.cast`), `trace.json`, TRX test reports, and Stryker mutation reports. A 60-90 s cloud-run recording (terminal and Aspire dashboard) is coming later.

### Invariants

| Invariant | Enforcement layer | Where | Proof |
|---|---|---|---|
| Ledger rows are never updated or deleted | SQL `DENY UPDATE, DELETE, ALTER` for `custody_app`, `INSTEAD OF` trigger, ast-grep rule 003 | `adapters/CustodyLog.Adapters.Sql/Migrations`, `lint/rules/003-ledger-append-only.yml` | `LedgerPermissionTests`, `LedgerTriggerTests` |
| The chain cannot fork | `UNIQUE(seq)`, `UNIQUE(prev_hash)`, single `ledger_head` row lock, fixed genesis hash | `adapters/CustodyLog.Adapters.Sql` | `ChainConstraintTests` |
| Hash input is unambiguous | Versioned, length-prefixed binary encoding; independent Python reference and shared vectors | `core/CustodyLog.Core/Ledger/EntryCodec.cs`, `contracts/ledger-vectors.json` | `VectorTests`, `CodecProperties`, `smoke` |
| One eligible accept wins; one pending request per item | Filtered unique index, `rowversion` concurrency check, eligibility rules inside the accept transaction | `adapters/CustodyLog.Adapters.Sql/Commands/CustodyCommands.cs`, `core/CustodyLog.Core/Handovers/HandoverRules.cs` | `ConcurrentAcceptTests`, `mise run proof double-accept --seed 1` |
| Expiry and accept cannot both win; expiry is not lost | Database clock (`SYSUTCDATETIME()`), outbox written in the request transaction, idempotent consumer | `adapters/CustodyLog.Adapters.Sql/Commands/CustodyCommands.cs`, `app/CustodyLog.Worker` | `ExpiryTests`, `WorkerTests`, `mise run proof expiry --seed 1` |
| Edits, deletions, and reorderings are located | Verifier recomputes every entry hash and checks canonical JSON | `core/CustodyLog.Core/Verification/ChainVerifier.cs` | `mise run proof tamper-edit --seed 1`, `VerifierProperties`, `VerifyTamperTests` |
| Truncation and consistent rewrites are detected up to the last checkpoint | ES256 checkpoints listed from blob storage and compared with recomputed heads | `adapters/CustodyLog.Adapters.Blob`, `core/CustodyLog.Core/Verification/ChainVerifier.cs` | `mise run proof tamper-rewrite --seed 1`, `VerifyTamperTests` |
| Every entry names who acted | Actor taken from the JWT `sub` claim (ordinal, case-sensitive) and hashed into the entry | `app/CustodyLog.Api` | `ChainPropertyTests` |
| `core/` has no I/O, framework, or cloud references | ArchUnitNET allowlist and file-system ban, ast-grep rule 001, project check | `tests/CustodyLog.Architecture.Tests`, `scripts/check-structure.sh` | `mise run verify` |

## Quick start

Requirements: Linux x86-64, Docker, and [mise](https://mise.jdx.dev).

Install the pinned toolchain (.NET SDK 10.0.405, ast-grep, gitleaks, actionlint, shellcheck, zizmor, jq, Redocly CLI, asciinema, agg):

```bash
mise install
```

Run the fast verification suite (no Docker required):

```bash
mise run verify
```

Run the local stack with the Aspire dashboard (SQL Server, Service Bus emulator, Azurite, one-shot provisioner, API, and worker):

```bash
mise run aspire:run
```

Issue a local development JWT for API requests (add `--claim role=auditor` to read `/ledger` and `/ledger/head`):

```bash
dotnet user-jwts create --project app/CustodyLog.Api --audience custody-log --name officer-ana --claim unit=evidence-room
```

## Walkthrough

Start the local stack with `mise run aspire:run` and open the Aspire dashboard URL printed in the terminal. Wait until `provisioner` shows **Finished** and `api` and `worker` show **Running**.

Set `API` to the `api` endpoint shown in the dashboard, then issue three local tokens (the OpenAPI document is available without a token at `$API/openapi/v1.json`):

```bash
API=http://localhost:<api-port>
ANA=$(dotnet user-jwts create --project app/CustodyLog.Api --audience custody-log --name officer-ana --claim unit=evidence-room --output token)
BEN=$(dotnet user-jwts create --project app/CustodyLog.Api --audience custody-log --name officer-ben --output token)
AUD=$(dotnet user-jwts create --project app/CustodyLog.Api --audience custody-log --name auditor-ann --claim role=auditor --output token)
```

Register an item as `officer-ana`, request a handover to `officer-ben`, accept it as `officer-ben`, and check the ledger head as `auditor-ann`:

```bash
ITEM=$(curl -s -X POST "$API/items" -H "Authorization: Bearer $ANA" -H 'Content-Type: application/json' \
  -d '{"description":"Laptop, grey, serial SYN-0001","caseRef":"CASE-2026-0042"}' | jq -r .id)
HO=$(curl -s -X POST "$API/items/$ITEM/handovers" -H "Authorization: Bearer $ANA" -H 'Content-Type: application/json' \
  -d '{"to":{"kind":"person","id":"officer-ben"},"expiresInSeconds":3600}' | jq -r .id)
curl -s -X POST "$API/handovers/$HO/accept" -H "Authorization: Bearer $BEN"   # 200, "status":"accepted"
curl -s "$API/ledger/head" -H "Authorization: Bearer $AUD"                    # {"seq":3,"entryHash":"..."}
```

To verify the chain against signed checkpoints, open the `worker` resource in the dashboard and copy two environment variables: `ConnectionStrings__Verifier` (the read-only `custody_verifier` login) and `CHECKPOINTS_CONNECTIONSTRING` (Azurite). The provisioner writes the local signing key pair to `app/CustodyLog.AppHost/.keys/`.

```bash
export CUSTODY_SQL='<ConnectionStrings__Verifier value>'
export CUSTODY_BLOB='<CHECKPOINTS_CONNECTIONSTRING value>'
dotnet run --project app/CustodyLog.Cli -- verify --container checkpoints \
  --public-key app/CustodyLog.AppHost/.keys/local-dev-1.pub.pem
```

Before the next checkpoint is signed, this exits `0` and prints `ok` followed by an `unanchored:` range for any new entries (for example, `unanchored: seq 1..3`). The worker signs a checkpoint every 30 seconds; once seq 3 is anchored, the same command prints only `ok`. Press `Ctrl+C` in the Aspire terminal to stop the stack and remove its containers.

## Verify it yourself

Without Docker, download [`proof-pack-v0.1.1.zip`](https://github.com/kristofsbe/custody-log/releases/download/v0.1.1/proof-pack-v0.1.1.zip) from the [v0.1.1 release](https://github.com/kristofsbe/custody-log/releases/tag/v0.1.1) and inspect `index.json`, the scenario summaries, terminal recordings, `trace.json`, TRX test reports, and mutation report.

Locally with Docker:

```bash
mise run verify                 # static gates, contract checks, secret scan, build, 325 unit/property/architecture tests
mise run test:integration       # 120 integration tests against real SQL Server, Service Bus emulator, and Azurite
mise run proof all --seed 1     # all 6 fail-closed proof scenarios; writes proof/out/<sha>/<scenario>/1/
mise run proof:pack --run-tests # builds proof/out/proof-pack-<tag-or-sha>.zip with summaries, TRX, and mutation reports
```

Each proof run clears its output directory first, issues a fresh random run ID, and passes only when `summary.json` records that run ID, commit SHA, scenario, seed, `completed: true`, `passed: true`, and every declared assertion as passed.

## Architecture

```text
API (ASP.NET Core minimal APIs, JWT; actor = token sub)
  └─ EF Core ─▶ SQL Server (custody_app login)
       ledger        one global append-only hash chain (seq, prev_hash, canonical payload, entry_hash)
       ledger_head   single row (UPDLOCK, HOLDLOCK) serializing appends with no seq gaps
       handovers     at most one pending per item (filtered unique index), rowversion
       expiry_outbox written in the same transaction as the handover request

Worker
  outbox dispatcher ─▶ Azure Service Bus scheduled message ─▶ idempotent expiry consumer
  checkpoint scheduler: sign {seq, headHash, keyId, signedAt} with ES256 ─▶ Azure Blob Storage (If-None-Match: *)

custody verify (CLI)
  1. list and validate checkpoints directly from blob storage
  2. read ledger from one SQL SNAPSHOT transaction via custody_verifier (SELECT on ledger only)
```

- **Pure domain core (`core/CustodyLog.Core`):** binary codec, canonical JSON writer/parser, hash chain appender, checkpoint validator, chain verifier, and handover rules. Imports only `System*` and `CustodyLog.Core*`.
- **Database controls (`adapters/CustodyLog.Adapters.Sql`):** `custody_app` has no `UPDATE`, `DELETE`, or `ALTER` rights on `ledger`; `custody_verifier` has `SELECT` on `ledger` only. Identity columns use binary collation (`Latin1_General_100_BIN2`) so `Officer-Ana` and `officer-ana` are distinct people.
- **Read boundary:** `custody verify` always lists checkpoints from blob storage before opening its SQL `SNAPSHOT` transaction, preventing a concurrent append from looking like truncation.

## Mutation testing and static checks

Stryker.NET 5.2.0 on `core/CustodyLog.Core` scored **93.71%** in `v0.1.1` (846 killed, 3 timeouts, 57 survived, 0 no coverage). The release workflow (and the manual `mutation` workflow) runs `scripts/check-critical-mutants.sh` and fail if any of the 21 critical mutants in [gates/critical-mutants.json](gates/critical-mutants.json) survives or if the score drops below 90%. Accepted survivors are documented in [gates/critical-mutants.md](gates/critical-mutants.md).

Static ast-grep rules (each verified against failing canary fixtures in `mise run verify`):

| Rule | What it enforces |
|---|---|
| `001-core-no-infrastructure-using` | `core/` imports only `System*` and `CustodyLog.Core*`; move I/O and framework code to `adapters/` or `app/`. |
| `002-no-sync-over-async` | Disallows `.Result` and `.Wait()` on tasks; callers must `await`. |
| `003-ledger-append-only` | Disallows `Update`, `Remove`, `Attach`, `ExecuteUpdate`, and `ExecuteDelete` on the ledger set; appends go through `LedgerAppender`. |

## Limits and what is not included

**Threat model limits:**

- Provides tamper evidence, not legal admissibility.
- Protects against an administrator with full database rights (`sa` or owner) only while the signing key and checkpoint blob storage stay outside database-administrator control.
- Truncation or a consistent rewrite after the last signed checkpoint is not detected; those rows are reported as `unanchored`.
- Verification stops at the first chain finding and reports it; later damage in the same chain is not listed in that run.

**Environment and test limits:**

- Tested on GitHub-hosted `ubuntu-latest` and Linux x86-64. The pinned SQL Server 2022 CU28 image is amd64-only.
- Pinned container images: SQL Server `2022-CU28-GDR1-ubuntu-22.04`, Service Bus emulator `2.0.1`, and Azurite `3.38.0` (all pinned by digest in `tests/CustodyLog.Testing/ContainerImages.cs`).
- The Service Bus emulator delivers scheduled messages on time but does not cancel them reliably; the design never cancels scheduled messages and relies on the idempotent expiry handler.
- Azure Key Vault signing (`ManagedKeyChainSigner`) is tested only against an in-memory fake cryptography client in CI; no cloud key vault is called during tests.

**Not included (what a real deployment would add):**

- Locked time-based immutability policy on the checkpoint blob container (left unlocked for local/demo teardown; writes still use `If-None-Match: *`).
- Key Vault purge protection and managed-identity SQL users (`CREATE USER ... FROM EXTERNAL PROVIDER`).
- Per-item read authorization (currently any authenticated caller can read items, histories, and handovers; only `role=auditor` can read `/ledger` and `/ledger/head`).
- Alerting and monitoring wired to `custody verify` exit codes.

## How this was built

AI coding agents wrote the codebase under one lead agent. Each implementer agent owned a bounded slice (`core/`, the SQL adapter, the API, the CLI and signing adapters, the worker, or the proof runner) and worked from a written brief. Before any pull request was merged, a separate verifier agent wrote adversarial tests to try to break the change and ran `mise run verify` alongside the container integration tests. External review rounds also checked the encoding spec and code, and every merge had to pass the gates listed in this README.

One catch from that process: in PR #10, the core agent's checkpoint parser threw an exception on a lone UTF-16 surrogate in `keyId` (`"keyId":"\ud800"`), which would have let anyone with blob write access crash `custody verify` instead of producing `bad-signature`. The verifier agent's test `CheckpointDocumentWithLoneSurrogatesIsInvalidNotAnError` caught the flaw before merge. More rejected changes are recorded in [docs/decisions.md](docs/decisions.md#rejected-agent-changes).

## Decisions and further reading

- [docs/proof.md](docs/proof.md) — full test, scenario, and mutation summary for `v0.1.1`.
- [docs/decisions.md](docs/decisions.md) — architecture decision records (why a hand-built chain instead of SQL Server ledger tables, threat model, binary encoding, read boundaries, scheduled messages vs polling, fail-closed proof runner).
- [docs/ledger-encoding.md](docs/ledger-encoding.md) — normative v1 entry encoding, canonical JSON, checkpoint format, and verifier output rules.
- [contracts/openapi.yaml](contracts/openapi.yaml) — OpenAPI 3.1 API specification (checked against the running API in `ContractConformanceTests`).
- [gates/critical-mutants.md](gates/critical-mutants.md) — critical mutant table and rationale for accepted survivors.

One concrete example of how review tightened the design (commit `3c8a398`, recorded in [docs/decisions.md](docs/decisions.md)): an early review found that comparing checkpoints against stored `entry_hash` values allowed an edited row with untouched stored hashes to still look anchored. The spec and `ChainVerifier` were changed to compare checkpoints only against recomputed heads of the verified prefix, locked in by the `actor-edited-hashes-untouched` reference vector.
