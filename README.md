<!-- draft: needs Gemini pass -->

# custody-log

A tamper-evident chain of custody for police evidence. .NET 10 API and worker on SQL Server, Azure Service Bus scheduled messages, signed checkpoints in blob storage, Aspire for local orchestration.

![custody verify catching an edit made by a database administrator](docs/media/demo.gif)

**Key numbers** (v0.1.0, all from CI-built artifacts):

- 16 officers accept the same handover at the same moment: exactly 1 succeeds, 15 get `409 already-resolved` (5 seeded rounds on real SQL Server).
- 11 tamper cases (edit, forged link, deleted row, truncated tail, consistent rewrite, edited checkpoint, untrusted key) each reported with the exact line from the spec.
- 286 unit and property tests, 110 integration tests on real containers, 6 proof scenarios.
- Mutation score 93.46 % on `core/`; all 21 named critical mutants are killed.

## Proof

Summary with numbers: [docs/proof.md](docs/proof.md). Full proof pack (scenario summaries, terminal recordings, OpenTelemetry trace, test and mutation reports): the `proof-pack-<tag>.zip` asset of each [release](https://github.com/kristofsbe/custody-log/releases).

## 1. Recording

The 60-90 s recording (terminal and Aspire dashboard) is added with the cloud run. Until then each proof scenario has a terminal recording (`cast.cast`) in the proof pack.

## 2. Architecture and claim

```
API (ASP.NET Core minimal APIs, JWT; actor = token subject)
  └─ EF Core ─▶ SQL Server
       ledger        one global append-only hash chain (seq, prev_hash, canonical payload incl. item and actor)
       handovers     at most one pending per item (filtered unique index), rowversion
       expiry_outbox written in the same transaction as the request
Worker
  outbox dispatcher ─▶ Service Bus scheduled message ─▶ expiry consumer (idempotent)
  checkpoint scheduler: sign {seq, head hash, key id} with ES256 ─▶ blob storage (never overwritten)
custody verify (CLI): checkpoints from blob storage first, then one ledger snapshot via a read-only login
```

**Claim:** only one eligible officer can accept a handover. The verifier locates the first damaged row, gap or broken link, and detects truncation or a consistent rewrite when it conflicts with a signed checkpoint. Entries after the last checkpoint are shown as unanchored.

**Limits:** tamper evidence, not legal admissibility. Protects against an administrator with full database rights, as long as signing and blob storage permissions stay separate from database rights. A rewrite after the last checkpoint is not detected; those entries are listed as unanchored. Only the first chain finding is located; later damage in the same run is not listed.

## 3. Invariants

| Invariant | Enforcement layer | Where | Proof |
|---|---|---|---|
| Ledger rows are never updated or deleted | DB: `DENY UPDATE, DELETE` for the app role, `INSTEAD OF` trigger; lint rule 003 | `adapters/CustodyLog.Adapters.Sql/Migrations`, `lint/rules/003-ledger-append-only.yml` | `LedgerPermissionTests`, `LedgerTriggerTests` |
| The chain cannot fork | DB: `UNIQUE(seq)`, `UNIQUE(prev_hash)`, single head row; fixed genesis hash | `adapters/CustodyLog.Adapters.Sql` | `ChainConstraintTests` |
| Hash input is unambiguous | One versioned, length-prefixed encoder; independent Python reference and vectors | `core/`, `contracts/ledger-vectors.json` | vector tests, round-trip properties |
| One eligible accept wins, one pending request per item | Filtered unique index, rowversion, eligibility check in the accept transaction | `CustodyCommands`, `HandoverRules` | `mise run proof double-accept --seed 1` |
| Expiry and accept cannot both win; expiry is never lost | Database clock, outbox in the request transaction, idempotent consumer | `CustodyCommands`, `app/CustodyLog.Worker` | `mise run proof expiry --seed 1` |
| Edits, deletions and reorderings are located | Verifier recomputes every hash | `core/` `ChainVerifier` | `mise run proof tamper-edit --seed 1`, verifier properties |
| Truncation and consistent rewrites are detected up to the last checkpoint | Signed checkpoints listed from blob storage, compared with recomputed heads | `adapters/CustodyLog.Adapters.Blob`, `ChainVerifier` | `mise run proof tamper-rewrite --seed 1` |
| Every entry names who did it | Actor from the JWT subject inside the hashed payload | `app/CustodyLog.Api` | API chain property test |
| `core/` has no I/O, framework or cloud references | ArchUnitNET allowlist, ast-grep rule 001, project check | `tests/CustodyLog.Architecture.Tests`, `scripts/check-structure.sh` | `mise run verify` |

## 4. Reproduce

Requirements: Linux x86-64, Docker, [mise](https://mise.jdx.dev).

```
mise install
mise run verify                 # all static gates and unit/property tests
mise run test:integration       # container tests
mise run proof all --seed 1     # proof scenarios; output in proof/out/<sha>/
mise run aspire:run             # local stack with the Aspire dashboard
```

## 6. Tested matrix and known limits

- Tested on GitHub-hosted `ubuntu-latest` and on one Linux x86-64 workstation. SQL Server 2022 CU28, Service Bus emulator 2.0.1, Azurite 3.38.0, all pinned by digest.
- The Service Bus emulator delivers scheduled messages on time but does not cancel them; the design never cancels.
- Key Vault signing is tested against a fake client only; the cloud run uses the real service.
- What production would add: locked time-based immutability on the checkpoint container, Key Vault purge protection, per-item read authorization, alerting on verifier findings.

## 7. Mutation and corrections ledger

Stryker.NET on `core/`: 93.46 %. The nightly and release workflows fail when any mutant in `gates/critical-mutants.json` survives or the score drops below 90 %.

Corrections ledger (each rule has failing fixtures that must fire):

| Rule | Fix it asks for |
|---|---|
| `001-core-no-infrastructure-using` | `core/` imports only `System*` and `CustodyLog.Core*`; move other code to `adapters/` or `app/`. |
| `002-no-sync-over-async` | No `.Result` / `.Wait()` on tasks; use `await`. |
| `003-ledger-append-only` | No `Update`, `Remove`, `Attach`, `ExecuteUpdate` or `ExecuteDelete` on the ledger set; append through `LedgerAppender`. |

## 8. Decisions and how this was built

Decisions: [docs/decisions.md](docs/decisions.md) (why not SQL Server ledger tables, threat model, encoding, read boundaries, scheduled messages vs polling). Encoding spec: [docs/ledger-encoding.md](docs/ledger-encoding.md). API contract: [contracts/openapi.yaml](contracts/openapi.yaml).

Built by AI coding agents under a lead agent: one implementer per bounded directory (core, SQL, API, CLI, worker, proof), and a verifier agent that adds adversarial tests to a pull request before merge. Examples of agent changes that checks rejected:

- The verifier agent's adversarial property found that a checkpoint document with a lone surrogate crashed `custody verify` instead of reporting `bad-signature`; fixed before merge.
- `mise run verify` caught a core test that built its input from an unseeded signature and failed about 6 % of the time.
- An external review found that the first verifier compared checkpoints with stored hashes, so an edited row with untouched hashes still looked anchored; the spec and verifier now use recomputed heads, with a vector for that case.
