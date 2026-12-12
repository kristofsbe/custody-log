# Custody Log

An API for tracking police evidence from one person to the next. The evidence room needs to know **who holds an item now**, when it changed hands and whether anyone has altered its history.

Ana registers a grey laptop and requests a handover to the evidence room. She remains responsible until Ben accepts it. Later, an auditor can verify the handover independently of the API.

![Ana registers the laptop, Ben accepts it, a second acceptance is refused and an auditor checks the record.](docs/media/demo.gif)

[Watch the illustrated handover (24 s, MP4)](docs/media/demo.mp4) · [Still image](docs/media/overview.png) · [Try it with the API](docs/walkthrough.md)

## Who holds the laptop?

| Action | Entry in the item history | Holder |
| --- | --- | --- |
| Ana registers the laptop | `ItemRegistered` | Ana |
| Ana requests a transfer | `HandoverRequested` | Ana |
| Ben accepts for the evidence room | `HandoverAccepted` | Ben |
| Another clerk tries to accept the same request | None. The API returns `409 already-resolved`. | Ben |

If the request is still open at the deadline, it expires and custody stays with Ana. The item history shows both the request and its expiry.

## How it works

![The API commits custody changes to SQL Server. A worker handles expiry and signs checkpoints in blob storage. The verifier reads both stores independently.](docs/media/architecture.svg)

**One transfer, one transaction.** The ASP.NET Core API takes the caller’s identity from a validated token. The [handover rules](core/CustodyLog.Core/Handovers/HandoverRules.cs) check the recipient and deadline. [EF Core](adapters/CustodyLog.Adapters.Sql/Commands/CustodyCommands.cs) saves the request status, holder and ledger entry in one SQL Server transaction. If two clerks submit together, a `rowversion` check prevents the second write. The losing transaction rolls back and reads the resolved request.

**Expiry follows the database clock.** The request transaction also records work for the [dispatcher](app/CustodyLog.Worker/ExpiryDispatcher.cs). It schedules an Azure Service Bus message for the deadline. The API refuses overdue requests even if the message runs late. If Ben already accepted, the handler leaves the item alone.

**An independent audit.** Each entry includes the preceding entry’s hash. A database owner could rewrite that chain and recalculate every hash. The [checkpoint worker](adapters/CustodyLog.Adapters.Blob/CheckpointJob.cs) therefore verifies the ledger, signs the latest hash and saves the signature in separate blob storage. The [verifier](core/CustodyLog.Core/Verification/ChainVerifier.cs) reads those checkpoints first, then recomputes the chain from one SQL snapshot. That order keeps a concurrent handover from looking like missing history.

## Run locally

Use Linux x86-64, Docker and [mise](https://mise.jdx.dev). The local stack uses SQL Server, the Service Bus emulator and Azurite. No Azure account is needed.

```bash
mise install
mise run proof double-accept --seed 1
```

The first example submits the same request from two desks. A second round increases contention on a separate item. Look for one `200 OK`, one `409` and one acceptance in the ledger. The scenario starts and stops its own containers. To step through the requests yourself, follow the [Aspire walkthrough](docs/walkthrough.md).

## Verification

The [v0.1.1 release](https://github.com/kristofsbe/custody-log/releases/tag/v0.1.1) includes [recorded runs and test reports](https://github.com/kristofsbe/custody-log/releases/download/v0.1.1/proof-pack-v0.1.1.zip). All 28 assertions across six scenarios passed, including an edited record, a rewritten chain and an expiry message that arrives after acceptance. The release passed 325 unit, property and architecture tests and 120 integration tests. Mutation testing caught all 21 [critical changes](gates/critical-mutants.md) deliberately introduced into the core logic.

```bash
mise run verify                     # .NET 10 build, tests and static checks without Docker
mise run test:integration           # SQL Server and the local emulators
mise run proof all --seed 1         # recorded scenarios, including tamper tests
```

[Results and test methods](docs/proof.md) · [HTTP contract](contracts/openapi.yaml) · [Ledger format](docs/ledger-encoding.md) · [Design decisions](docs/decisions.md)

## Scope and trade-offs

- A single chain gives the auditor one signed value for the entire history. Appends take turns on one row, and each checkpoint reads the whole ledger. The concurrency tests check correctness. Throughput has not been benchmarked.
- The verifier checks ledger history. It cannot establish physical possession or detect changes confined to the separate current-holder table. Rewriting or truncating entries after the last signed checkpoint can also escape detection. The verifier labels any remaining unsigned entries `unanchored`.
- A deployment would need case-level read permissions, separate control of the signing key and checkpoint storage, and locked retention. The demo allows authenticated users to read items. Only auditors can read the global ledger through the API. The [Azure deployment plan](docs/deploy.md) has not been run.

AI coding agents implemented the service from a written brief and reviewed the changes. The [review notes](docs/decisions.md#rejected-agent-changes) record changes rejected by tests. A separate [Python implementation](contracts/reference/ledger_ref.py) checks the C# encoding byte for byte.

[MIT licence](LICENSE)
