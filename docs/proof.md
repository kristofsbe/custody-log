<!-- draft: needs Gemini pass -->

# Proof summary

Every number below comes from CI on GitHub-hosted runners. The full proof pack for a release is the asset `proof-pack-<tag>.zip` on its [release page](https://github.com/kristofsbe/custody-log/releases); v0.1.0: [proof-pack-v0.1.0.zip](https://github.com/kristofsbe/custody-log/releases/download/v0.1.0/proof-pack-v0.1.0.zip).

## Proof scenarios

Each scenario starts SQL Server, the Service Bus emulator and Azurite (pinned by digest) with unique names and ports, drives the public interface (HTTP API and the `custody` CLI), checks an independent oracle, and writes `summary.json` plus a terminal recording. A run counts only with a fresh summary from that run that lists every expected assertion.

| Scenario | What it shows | Oracle |
|---|---|---|
| `double-accept` | 2 and then 8 clerks accept the same handover at once: one `200`, the rest `409 already-resolved` | plain SQL count of `HandoverAccepted`; `custody verify` ok |
| `tamper-edit` | the trigger blocks an `sa` edit; with the trigger disabled the edit goes through and `custody verify` reports `content-changed at seq N` and the checkpoint above it as unverifiable (exit 1) | checkpoint blobs |
| `tamper-rewrite` | `sa` deletes the tail and writes a correctly linked replacement chain; `custody verify` reports `checkpoint-mismatch at seq M` and the unanchored range (exit 1) | checkpoint blobs |
| `expiry` | a handover nobody accepts expires after 30 s via a scheduled message; custody stays with the sender; an accepted handover's expiry changes nothing | ledger query |
| `trace` | one accept request gives one OpenTelemetry trace (HTTP, `handover.accept`, SQL spans), exported as `trace.json` | span names |
| `smoke` | the core encoder reproduces a reference vector | `contracts/ledger-vectors.json` |

## Tests

| Suite | Count | Notes |
|---|---|---|
| Unit and property (`mise run verify`) | 286 | properties run 10,000 times per seed (1,000 for ECDSA), 2 fixed seeds + 1 logged random seed |
| Integration (`mise run test:integration`) | 110 | real SQL Server, Service Bus emulator, Azurite |
| Reference vectors | 15 entries, 10-entry chain, 15 verifier cases, 27 invalid decodes | produced by an independent Python implementation |

Concurrency: 16 parallel accepts by eligible unit members, 5 seeded rounds: each round exactly one `200` and fifteen `409 already-resolved`, one `HandoverAccepted` entry, holder = winner.

## Mutation

Stryker.NET 5.2.0 on `core/`: score 93.46 %. All 21 critical mutants in `gates/critical-mutants.json` are killed (for example the previous-hash comparison, the gap check, the payload key order, the overdue `>=` boundary and "sender is never eligible"). Accepted survivors and the reasons are listed in `gates/critical-mutants.md`.
