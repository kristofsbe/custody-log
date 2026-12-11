# Decisions

Short records of decisions, spikes and rejected agent changes. Newest last within each section.

## ADRs

### Foundation (step 0)
- **Toolchain via mise.** .NET SDK 10.0.405 (latest 10.0.4xx at step 0; `global.json` pins the same version with `rollForward: latestPatch`), ast-grep 0.51.3, gitleaks 8.30.1, actionlint 1.7.12, zizmor 1.33.1, asciinema 3.2.1 (`aqua:asciinema/asciinema`). CSharpier 1.4.2 and Stryker.NET 5.2.0 are local .NET tools.
- **shellcheck 0.12.0 pinned in mise (addition).** actionlint runs shellcheck on `run:` blocks only when it is on PATH; pinning it makes local and CI results the same. `verify` also runs it on `scripts/*.sh`.
- **Tests on Microsoft.Testing.Platform.** xunit.v3 4.0.4 depends on `xunit.v3.mtp-v2`; `global.json` selects the MTP runner for `dotnet test`.
- **Banned APIs** via BannedApiAnalyzers 5.6.0 as a `GlobalPackageReference`, so every project (canaries included) gets it. Besides the clock properties, the unseeded `Random` constructor and `Random.Shared` are banned in all projects: every random choice must come from a logged seed.
- **Core boundary canary is built through a project reference.** `lint/canaries/CoreBoundary` must compile so ArchUnitNET can inspect it, so the architecture test project references it. It is not in `CustodyLog.slnx` and nothing ships it. The banned-API canary is never part of any build except the one in `verify` that must fail, with RS0030 on exactly the lines marked `// RS0030` and one marked line per `BannedSymbols.txt` entry (catches a missing analyzer, a mistyped symbol ID, a dropped ban and a ban without a canary line).
- **Proof scenarios are listed explicitly** in `proof/scenarios/ScenarioCatalog.cs` (no reflection), so adding a scenario is a change in the gate-guarded path.
- **Gate guard covers more than the minimum list (addition).** It gates the gates and the code that implements them; see "Gated paths" below. Renames count on both sides.
- **`.editorconfig` lowers two `latest-all` rules:** CA2007 everywhere (no SynchronizationContext in console, ASP.NET Core or test hosts); CA5394 in `tests/` and `proof/` only (seeded `Random` is required for reproducible runs).

### ADR: Length-prefixed binary encoding for the entry hash

- **Decision:** `entryHash = SHA-256(encode(entry))` over a versioned, length-prefixed binary encoding (`docs/ledger-encoding.md`), not over canonical JSON.
- **Why:** every field has an explicit length and position, so two different entries can never produce the same bytes. Canonical JSON depends on escaping, number formatting and Unicode rules that differ between serializers; getting one of them wrong silently changes hashes. The binary form is small enough to implement twice (C# and the Python reference in `contracts/reference/`) and check against shared vectors.
- **Details:** magic `CLE1` gives domain separation (an entry hash can never be confused with a checkpoint hash, magic `CLC1`) and carries the version. The codec rejects anything it cannot round-trip (over-long fields, invalid UTF-8, unsorted or duplicate keys, trailing bytes) and knows the kind and exact key set of each v1 entry, so a writer bug fails at append time, not at verification. No Unicode normalization: the bytes the user sent are the bytes that are hashed.
- **Consequence:** new kinds or payload keys need format version 2.

### ADR: One global chain with a fixed genesis hash

- **Decision:** all items share one chain; `seq` starts at 1 without gaps; `prevHash(1) = SHA-256("custody-log/genesis/v1")`. The database enforces `UNIQUE(seq)` and `UNIQUE(prev_hash)`.
- **Why:** one chain cannot fork, one head hash covers the whole history, so one signed checkpoint anchors everything. Per-item chains would need one checkpoint per item (or a Merkle tree) and could not detect a deleted item. The cost is a serialization point on append, acceptable at evidence-room write rates.
- **Genesis:** a fixed, documented constant instead of all zeros, so the first link is verified like every other link and the genesis value is tied to this format version.

### ADR: Problem type URNs

- **Decision:** problem details use `type` values `urn:custody-log:problem:<name>` (`not-holder`, `not-eligible`, `forbidden`, `active-request-exists`, `already-resolved`, `request-overdue`, `not-found`, `validation`).
- **Why:** RFC 9457 requires a URI, and the project owns no domain; an `https://` URL on an unowned domain would invite dereferencing it. A URN is a stable identifier clients can switch on. 401 has no body (default JWT bearer behaviour, `WWW-Authenticate` header).

### ADR: Payload stored as JSON, required to be in canonical form

- **Decision:** the ledger row stores the payload as JSON text. The verifier re-encodes the entry from the columns and also requires the stored text to equal the canonical JSON form (sorted keys, no whitespace, only `"`, `\` and U+0000..U+001F escaped, control characters as lowercase `\u00xx`). Any other text is reported as `non-canonical payload at seq N`.
- **Why:** JSON keeps rows readable for people and queries. Without the canonical-form check, an attacker could change the stored text without changing its meaning (or a parser difference could hide a change); with it, the text has exactly one valid form per payload, so any byte change is reported. The escaping rule is minimal so it can be reproduced exactly in Python and C# with a hand-written writer; no built-in serializer setting produces it.

### ADR: Contract details not fixed by the plan

- Read access: any authenticated caller can read items, histories and handovers; only `role=auditor` can read `/ledger` and `/ledger/head`.
- The sender of a handover is never eligible to accept or decline it; a request to oneself is a validation error.
- Decline follows the same `request-overdue` rule as accept.
- A pending request blocks a new request for the item until it is resolved, also after `expiresAt` and before the expiry worker runs.
- Person and unit ids match `^[A-Za-z0-9][A-Za-z0-9._@-]{0,127}$`; `:` is reserved for system actors such as `system:expiry`.
- Verifier output order and anchoring: see "ADR: Verifier anchoring" below and docs/ledger-encoding.md section 9 (superseded the earlier one-line rule).

### ADR: Aspire 17 AppHost format and images (from spike 4)
- The plan named `Aspire.AppHost.Sdk` 17; the 17.0.1 templates no longer use it. The AppHost is a `Microsoft.NET.Sdk` project with `Aspire.Hosting.AppHost` 17.0.1 and `aspire.config.json`; projects are added with `AddDotnetProject(name, path)` from `Aspire.Hosting.Dotnet`.
- Building a C# AppHost downloads the Aspire CLI bundle (about 380 MB). The AppHost and Aspire-hosted tests stay out of the CI solution build; CI integration tests use Testcontainers.
- Aspire 17.0.1 pulls `Microsoft.Bcl.Cryptography` 10.0.15 (NU1903 with warnings as errors); pin 10.0.16 centrally.
- Pinned images: Service Bus emulator `mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1@sha256:5a96d893b245031740f7d46e0fe5ff282d24b78c4b7d761dd57590f3f010a9b3`; SQL Server `mcr.microsoft.com/mssql/server:2022-CU28-GDR1-ubuntu-22.04@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff`.

### Gated paths
`gate-guard` (`.github/workflows/gate-guard.yml`) fails a PR that changes any of these paths without the `gate-change` label. Matching is case-insensitive; "any depth" means the file name matches in every directory. Both sides of a rename count. `scripts/test-gate-guard.sh` (in `verify`) runs the workflow's own script against this list with a stub `gh`.

| Path | Reason |
|---|---|
| `.github/**` | Workflows, including CI and gate-guard itself. |
| `gates/**` | Reserved for gate definitions. |
| `lint/**` | ast-grep rules, rule tests, snapshots and all canaries (ArchUnitNET, banned API, proof, scan). |
| `sgconfig.yml` | Points ast-grep at the rules and rule tests. |
| `contracts/redocly.yaml`, `contracts/.redocly.lint-ignore.yaml` | Select and silence OpenAPI lint rules for the contract check in `verify`. |
| `proof/**` | Runner (summary writing, fail-closed logic), scenarios, catalog, inventory and helpers. |
| `scripts/**` | `verify`, proof entry points, proof selection, canary and gate tests. |
| `tests/CustodyLog.Architecture.Tests/**` | ArchUnitNET core boundary rules and their canary tests. |
| `mise.toml`, `.mise.toml`, `mise.*.toml`, `mise/**`, `.mise/**`, `.tool-versions` | Tool versions and the `verify`/`proof` task definitions. |
| `.config/**` | Local .NET tools (`dotnet-tools.json`: CSharpier, Stryker) and other tool config. |
| `global.json` (any depth) | SDK version and the test runner. |
| `Directory.Build.props`, `Directory.Build.targets`, `Directory.Build.rsp`, `Directory.Solution.props/.targets` (any depth) | Warnings as errors, analysis level, banned-symbol wiring; can disable analyzers for a subtree. |
| `.editorconfig` (any depth) | Analyzer severities and formatting. |
| `*.sln`, `*.slnx`, `*.slnf` (any depth) | Which projects are built and tested. |
| `nuget.config` (any depth) | Package sources and source mapping. |
| `.gitleaks.toml`, `.gitleaksignore` (any depth) | Secret-scan rules and allowlist. |
| `.csharpierignore`, `.csharpierrc*` (any depth) | Can exclude files from the format check. |
| `stryker-config.json` (any depth) | Mutation testing thresholds. |
| `BannedSymbols.txt` (any depth) | Banned APIs. |

Not gated: `Directory.Packages.props` and lockfiles (version bumps need no gate review; removing the analyzer `GlobalPackageReference` fails the banned-API canary), product code, product tests other than the architecture tests, docs.

### gate-guard runs on pull_request_target through a repo Actions policy
- The first gate-guard versions ended in `startup_failure` on every `pull_request_target` event. Cause: GitHub's default Actions event policy blocks `pull_request_target` on public repos. A repo Actions policy ("gate-guard may run on pull_request_target": `restrict_action_events`, `allowed_events: [pull_request_target]`, workflow path include `.github/workflows/gate-guard.yml`, enforcement active) allows it for that one file.
- Never rename or move `gate-guard.yml`. If it ever moves, the policy path must change with it (`gh api repos/kristofsbe/custody-log/actions/policies`).
- Labels are read through the API at run time, not from the event payload, because the "opened" and "labeled" runs can race.
- The guard fails closed when the PR files API lists fewer files than the PR changed (the API stops at 3000) or when the path match itself errors.
- The negative case (gated path, no label, exit 1) is tested locally by `scripts/test-gate-guard.sh`. CI never runs deliberate failing gate PRs.

### ADR: PR proof selection never selects nothing
- **Decision:** on PRs, `scripts/proof-select.sh <base-sha>` picks the scenarios from `git diff --name-status -M <base>...HEAD` (both sides of renames, deletions included). Each catalog entry declares the path prefixes it covers; `SelectsAll` prefixes (`core/`, `adapters/`, `app/`, `proof/runner/`, the catalog and inventory) select all; a path that maps to nothing and is not in `SelectsNone` is ambiguous and selects all; only when every changed path is in `SelectsNone` (docs, lint, core and architecture tests, top-level docs) does it select `smoke`, and it prints that. Push to main runs `all`.
- **Removed scenarios:** `proof/scenarios/inventory.txt` lists every scenario; `verify` checks it equals the runner catalog. Selection fails when a name in the base inventory is missing at HEAD, unless the PR has the `gate-change` label (CI passes it as `GATE_CHANGE` from the event; `ci.yml` also runs on `labeled`/`unlabeled` so adding the label re-runs it).
- **Why:** the old fixed `smoke` on PRs let a PR break any other scenario without running it, and an empty selection would pass silently.

### ADR: The proof fails closed
- **Decision:** `scripts/proof.sh` deletes the output directory of each selected scenario and seed, passes a fresh random run id, and after the run accepts only a `summary.json` that holds exactly one JSON object (not empty, not two documents, not an array) with that run id, the same sha, scenario and seed, `completed: true`, `passed: true` and every assertion name the catalog declares for the scenario, all passed. The runner writes the summary atomically (temp file + rename) twice: `completed: false` before the scenario starts, `completed: true` after cleanup finished. It fails a run that records an undeclared assertion or misses a declared one. A failing, malformed or empty catalog fails discovery.
- **Why:** a runner that exits 0 early, crashes before writing, leaves an older passing file, or an asciinema wrapper that swallows the exit code would otherwise look green.
- **Tests:** `scripts/test-proof.sh` (in `verify`) drives `proof.sh` with a fake runner and fake asciinema (early exit, crash, stale and foreign summaries, wrong sha/seed/scenario, missing assertions, bad catalog) and with the real runner built in the `ProofCanaries` configuration, which adds the known-bad scenarios in `lint/canaries/Proof` (exit early, crash, throw, return after the first check, undeclared check, cleanup that throws) plus a passing control.

### ADR: Scenario cleanup errors fail the run
- `ScenarioContext.RegisterCleanup` takes `IAsyncDisposable` or `Func<ValueTask>`; cleanups run last registered first after the scenario, also when it throws. Each exception becomes a failed assertion named `cleanup`. Scripts never put `|| true` on teardown commands; `verify` greps for it.

### ADR: Core may only import System and CustodyLog.Core
- **ast-grep rule 001 is an allowlist.** Inside `core/**`, every `using` directive (plain, `global`, `static`, alias, `global using static`, alias to a generic or tuple) may contain only `System`, `System.*`, `CustodyLog.Core`, `CustodyLog.Core.*`, predefined type keywords and type punctuation. Tuple aliases with element names are rejected (use a record).
- **ArchUnitNET** adds an allowlist rule (core types depend only on `System*` and `CustodyLog.Core*`, written as "no dependency outside" because `OnlyDependOnTypesThat` ignores types outside the loaded assemblies) next to the deny list, which stays for its clearer messages. A file-system rule bans `File`, `FileInfo`, `Directory`, `DirectoryInfo`, `FileSystemInfo`, `FileStream`, `FileStreamOptions`, `FileSystemWatcher`, `DriveInfo`, `Path` and `RandomAccess`, plus `StreamReader`/`StreamWriter` constructors that take a path; `MemoryStream` and readers over streams stay allowed. Every rule has canary types in `lint/canaries/CoreBoundary`.
- **`scripts/check-structure.sh`** fails when an evaluated `core/**/*.csproj` has a `PackageReference` other than the analyzer from `GlobalPackageReference`, a `FrameworkReference` other than `Microsoft.NETCore.App`, any `Reference`/`PackageDownload`, or a `ProjectReference` outside `core/`. It also requires the core, core test and architecture test projects in `CustodyLog.slnx`.
- **Scan canaries:** `ast-grep test` ignores a rule's `files:` globs. `scripts/canary-ast-grep-scan.sh` copies `lint/canaries/scan/<rule-id>/` (laid out like the repo) into a temp root with the real rules and requires `ast-grep scan` to report that rule on each fixture; a rule without a fixture fails. The repo scan passes tracked files explicitly, so an `.ignore` or `.gitignore` file cannot hide code from it.
- Canary types are named after what they do (`UsesOrm`, `UsesCloudMessaging`, `UsesWebFramework`, `UsesDatabaseClient`), not after products.

### ADR: Contract checks in verify
- `verify` runs `python3 -I contracts/reference/ledger_ref.py --check` and Redocly CLI 2.90.0 (`npm:@redocly/cli`, with Node 24.24.0, both pinned in mise; telemetry off) on `contracts/openapi.yaml` with `contracts/redocly.yaml`. jq 1.8.2 is pinned in mise too (proof scripts and gate tests).

### Parked (no work yet)
- PARK: the `gate-change` label carries forward to later pushes, and gate-guard runs are not serialised; the orchestrator reviews gate-change PRs after merge.
- PARK: reference implementation input-type validation, and `seq` range versus int64.
- PARK: leading zeros in `--seed` (`--seed 007` writes to a different directory than proof.sh checks, so it fails closed).

### ADR: Verifier anchors checkpoints to the recomputed chain (review fixes)
- **Decision:** a checkpoint at seq M is compared with the head at M recomputed from the columns of a prefix that passed the chain walk, never with a stored `entry_hash` alone. A checkpoint at or after the first damage is reported as `unverifiable: checkpoint seq M (first damage at seq D)` and anchors nothing; it counts as tampering (exit 1). Output order: chain finding, every `bad-signature`, the lowest `checkpoint-mismatch`, the lowest `unverifiable`, `unanchored`. This replaces the reporting line in "Contract details not fixed by the plan".
- **Why:** with the stored hash, editing the actor of seq 2 and leaving all stored hashes in place still "matched" a checkpoint at 3, which overstated what was anchored.
- **Claim:** the verifier locates the first damaged row, gap or broken link; detects truncation or a consistent rewrite when it conflicts with a signed checkpoint; entries after the last checkpoint are shown as unanchored. It does not locate every edit or deletion.

### ADR: Read boundaries for verification and checkpoints
- **Decision:** the verifier lists the checkpoints first, then reads the ledger from one consistent snapshot (one statement, or a transaction under `SNAPSHOT` isolation). A checkpoint is published only after its ledger transaction committed and only for a committed head.
- **Why:** in any other order a healthy concurrent append looks like truncation (a checkpoint beyond the rows that were read), and a checkpoint over an uncommitted head can name a head that a rollback removed.

### ADR: Ordinal identity comparisons
- **Decision:** `sub`, person ids, unit ids and roles are compared ordinal and case-sensitive everywhere, including SQL: identity columns use the `Latin1_General_100_BIN2` collation or comparisons use an explicit `COLLATE`.
- **Why:** the SQL Server default collation is case-insensitive, so `Clerk-Ben` could accept a handover addressed to `clerk-ben`, while the hashed `actor` would name a different person.

### ADR: Canonical payload JSON whitespace wording
- The canonical form has no whitespace between JSON tokens; whitespace inside strings is data. "No whitespace" in the payload ADR above means the same.

### ADR: SQL Server as the database
- **Decision:** SQL Server 2022 (a container locally and in CI; Azure SQL for the recorded deploy).
- **Why:** it is what EF Core work in .NET teams most often runs on, and it has every database-level control this design uses: `rowversion` as a native concurrency token, filtered unique indexes, `INSTEAD OF` triggers, `CHECK` constraints, `DENY` permissions and snapshot isolation. The sibling repos already cover PostgreSQL.
- **Cost:** the image is amd64 only; integration tests run on x86 machines (desk-1, GitHub-hosted `ubuntu-latest`).

### ADR: Hand-built hash chain instead of SQL Server ledger tables
- **Prior art:** SQL Server 2022 and Azure SQL ledger tables do the same job: append-only tables, a SHA-256 chain over transactions, database digests stored in immutable blob storage, `sp_verify_database_ledger`.
- **Decision:** build the chain by hand.
- **Why:** the project exists to show the mechanism (canonical encoding, one global chain, external signed anchor, locating the first changed entry). The verifier reads rows and blobs and needs no database engine; it reports `content-changed at seq N` instead of a pass/fail digest check; the encoding is portable to any database and reproduced by an independent Python reference. Ledger tables would tie the design to one engine.
- **In production on Azure SQL only,** ledger tables are a reasonable choice and could be combined with this chain.

### ADR: Least-privilege database principals
- **Roles (migration `DatabaseEnforcement`):** `custody_app`: `SELECT, INSERT` on `ledger` with `DENY UPDATE, DELETE, ALTER`; `SELECT, UPDATE` on `ledger_head` with `DENY INSERT, DELETE, ALTER`; `SELECT, INSERT, UPDATE` on `items`, `handovers`, `expiry_outbox`; no `DELETE` and no DDL anywhere. `custody_verifier`: `SELECT` on `ledger` only. There is no separate ledger history table; the `DENY`s on `ledger` cover the whole history.
- **Logins and users** come from `LoginProvisioner` (idempotent: creates the login or rotates its password, creates the user, adds it to the role). Names and passwords come from configuration; tests generate random ones. Migrations run as the owner, never as the app login.
- **Trigger:** `INSTEAD OF UPDATE, DELETE` on `ledger` raises error 51000, so even the owner cannot change history by accident. An owner can disable it (tested): that is the threat the hash chain and the signed checkpoints address. `TRUNCATE` needs `ALTER` (denied to the app) and fires no trigger; an owner who truncates is caught by the checkpoints.
- **Identity columns** (`actor`, `kind`, `holder`, `from_person`, `to_id`, `resolved_by`) use the binary collation `Latin1_General_100_BIN2` (see "Ordinal identity comparisons"); a test stores `officer-ana` and `Officer-Ana` as different people.
- **Azure SQL deploy:** users would be managed-identity users (`CREATE USER ... FROM EXTERNAL PROVIDER`) added to the same roles; `LoginProvisioner` is for SQL logins in containers.

### ADR: The head row is the append serialization point
- **Decision:** `ledger_head` holds one row (`CHECK (id = 1)`; seq, entry hash, `rowversion`), seeded with seq 0 and GENESIS. An append (`LedgerAppender.StageAppendAsync`) runs in one transaction: read the head `WITH (UPDLOCK, HOLDLOCK)`, build the entry with seq + 1 and prevHash = head hash, insert it, move the head, commit.
- **Why:** a second appender waits on the head lock and then sees the new head, so seq has no gaps and the chain cannot fork, without retries. `MAX(seq) + 1` would need retries or range locks under contention; an identity column leaves gaps on rollback, and the encoding requires none. `UNIQUE(seq)` and `UNIQUE(prev_hash)` stay as the backstop for code that bypasses the head.
- **Cost:** one append at a time across the system, acceptable at evidence-room write rates. Lock order is head first. `binary(32)` silently pads shorter values, so the appender rejects hashes that are not 32 bytes.

### ADR: Snapshot reads for the verifier
- **Decision:** the migration turns on `ALLOW_SNAPSHOT_ISOLATION`; the verifier reads the ledger inside a `SNAPSHOT` transaction.
- **Why:** the verifier must see one consistent ledger, and a long read must neither block appends nor wait for an open append transaction (both tested). `READ_COMMITTED_SNAPSHOT` stays off: it would change the read semantics of every app query for no gain (Azure SQL turns it on by default; the head lock serializes appends either way).

### Integration tests and the database adapter (wave 1B)
- **Separate solution.** Container tests live in `CustodyLog.Integration.slnx` and run with `mise run test:integration` (CI job `integration`). `verify` builds that solution (warnings as errors) but its `dotnet test` only covers `CustodyLog.slnx`, so it stays fast and needs no Docker. An `IsTestProject=false` switch does not work: `dotnet test` on Microsoft.Testing.Platform selects projects by `IsTestingPlatformApplication`.
- **Fixtures** (`tests/CustodyLog.Testing`): `DatabaseFixture` (assembly fixture; one server container on its own network; every test creates its own migrated database with its own app and verifier logins), `BrokerFixture` (the Service Bus emulator backed by that server over the shared network) and `BlobStoreFixture`. Random host ports and random passwords; containers and the network are removed on dispose.
- **Pinned images:** SQL Server and the emulator as in spike 4; Azurite `mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec` (current `latest`).
- **Microsoft.Data.SqlClient refuses invariant globalization mode**, so the adapter and the test projects set `InvariantGlobalization=false` (also needed for `dotnet ef`).
- **Column `payload_json`,** as in `docs/ledger-encoding.md` section 7 (the wave brief said `payload`).
- **EF migrations** are generated by `dotnet ef` (local tool `dotnet-ef` 10.0.16) and treated as generated code by the analyzers (`.editorconfig`); the hand-written SQL lives in `DatabaseEnforcement`, with `CREATE TRIGGER` wrapped in `EXEC` so the idempotent script works too.
### Core: details the spec leaves open (wave 1A)
- **Seq types.** The codec uses u64 for `seq`, as the spec defines it, so decoding never needs an error code the spec does not have. Stored rows use the `bigint` column type (`long`); `StoredLedgerRow.From` rejects an entry above `long.MaxValue`.
- **Verifier input types.** `StoredLedgerRow` takes the raw column values: `item_id` as a GUID (rendered lowercase for encoding), `occurred_at` as a `DateTime` read as UTC whatever its kind, hashes as raw bytes. A `prev_hash` that is not 32 bytes, or an `occurred_at` with sub-microsecond ticks, cannot be encoded faithfully and is reported as `content-changed` (check 3 runs before the link check). Adapters map NULL text columns to the empty string.
- **Checkpoint listing.** Only blob names of the exact form `checkpoints/{20 digits}.json` (value within u64) are checkpoints; other names under the prefix are ignored. A blob named for seq 0 is reported as `bad-signature checkpoint seq 0`.
- **Checkpoint document parsing.** Unknown members are ignored (they are not signed and cannot change the outcome); duplicate members make the document invalid; `formatVersion` and `seq` must be JSON integers; `signature` must be unpadded base64url that re-encodes to the same text.
- **Read order in code.** `ChainVerifier.CaptureCheckpoints(...)` returns the only object that can verify a ledger snapshot, so a caller lists checkpoints before reading rows. `CheckpointIssuer` takes a committed `ChainHead` and refuses seq 0.
- **Handover request check order:** validation (target id pattern, not to oneself, `expiresInSeconds` 30..604800 and a representable `expiresAt`), then `not-found` (caller), `not-holder`, `active-request-exists`. A request to a unit the holder belongs to is allowed; only a person request to oneself is a validation error.
- **Mutation runs.** Stryker runs the whole suite once per mutant, so it sets `CUSTODY_PROPERTY_MAX_RUNS` (properties run fewer iterations per seed) and a fixed `CUSTODY_PROPERTY_SEED`. Normal runs and CI never set either.

### Application transactions and HTTP API (wave 2A)
- **Database clock.** Every application transaction reads `SYSUTCDATETIME()` inside the transaction (after the head lock), truncated to microseconds (`DbClock`). `requestedAt`, `expiresAt`, overdue accepts and expiry all use it, so API hosts with skewed clocks agree on what is overdue.
- **One transaction per command** (`CustodyCommands`): register, request (request row + `HandoverRequested` + expiry outbox row), accept, decline, expire. Core decides (`HandoverRules`) and builds the entry (`ChainAppender`); the adapter only loads state, applies the decision and appends through the head lock. No message broker call inside a transaction.
- **Lost races become core results, never a 500.** Accept, decline and expire read the handover before the head lock and are guarded by its `rowversion`; a request is guarded by the filtered unique index. A `DbUpdateConcurrencyException` or a unique violation (2601/2627) rolls back and the command runs again on the committed state, where core answers `already-resolved` or `active-request-exists`. At most 3 attempts; the second attempt always sees the resolved state.
- **Reads** that combine tables (item, history) run in one `SNAPSHOT` transaction (`CustodyQueries`).
- **Request bodies are parsed strictly** (`additionalProperties: false`, duplicate members, JSON types) in the API; rules that belong to the domain (target id pattern, request to oneself, `expiresInSeconds` range) stay in core. `description` length counts code points; lone surrogates are a validation error, since the codec would reject them at append time.
- **Error mapping.** Core decisions map one to one to problem types; `traceId` (W3C trace id) is added to every problem. Malformed path ids do not match the route (`404` without a body).
- **Auth.** JWT bearer with `MapInboundClaims = false`; `sub` must match the person id pattern (else `401`); `unit` claims that do not match the unit id pattern are ignored; `role` is compared ordinally. Local tokens: `dotnet user-jwts create --project app/CustodyLog.Api --name officer-ana --claim unit=evidence-room` (add `--claim role=auditor` for `/ledger`); the tool writes issuer and audience to `appsettings.Development.json` and the key to user secrets. Tests sign tokens with a key generated per run.
- **Expiry tests use the contract minimum (30 s)** and wait for the database clock instead of a test-only lower bound: the bound is a core rule, and the adapter must not bypass core.
- **Contract conformance test** (`tests/CustodyLog.Api.Tests`) compares `contracts/openapi.yaml` with the generated `/openapi/v1.json`: paths, operations and response codes both ways, required request and success-response properties, and the set of problem type URNs. Problem extension members are checked on real responses. It runs in `test:integration` (the test assembly starts the database fixture).
- **Dependencies:** `Microsoft.AspNetCore.Authentication.JwtBearer` and `Microsoft.AspNetCore.OpenApi` 10.0.16; tests: `Microsoft.AspNetCore.Mvc.Testing` 10.0.16 and `YamlDotNet` 18.1.1 (reads the contract). JwtBearer pulls `Microsoft.Bcl.Cryptography` 10.0.2 (NU1903), pinned to 10.0.16 by a direct reference.
- **Append-only in code:** ast-grep rule `003-ledger-append-only` (no `Update`, `Remove`, `Attach`, `ExecuteUpdate`, `ExecuteDelete` on the ledger set). Not in `BannedSymbols.txt`: the analyzer bans a symbol for every entity set, not for the ledger set only.

### ADR: Threat model of the checkpoints
- **Protects against** an administrator with full database access (owner or `sa`) who edits, deletes, reorders, truncates or consistently rewrites ledger rows, including with the append-only trigger disabled. The chain walk locates the first damaged row, gap or broken link; a truncation or consistent rewrite is detected when it conflicts with a signed checkpoint; entries after the last checkpoint are reported as unanchored.
- **Assumes** the signing key and the checkpoint storage are controlled by other principals than the database: the signer is a non-exportable key in a managed key store that only the checkpoint worker's identity may use for `sign`; the container is writable by that identity only and, in production, has a locked time-based immutability policy. The verifier needs only the public key, `SELECT` on `ledger` and read access to the container.
- **Does not protect against** someone who controls both the database and the signing key (they can sign a rewritten head), a truncation or rewrite of entries that no checkpoint covers yet (the unanchored tail), or a deleted container when no one keeps a copy of the checkpoints.

### ADR: Checkpoints are listed from blob storage, never from the database
- **Decision:** `custody verify` lists `checkpoints/{seq:D20}.json` from the container itself and never reads checkpoint names, seqs or hashes from SQL.
- **Why:** the database administrator is the threat. A checkpoint list kept in SQL could be shortened together with the ledger, and a truncation would then match the remaining checkpoints. Listing from storage the administrator cannot write keeps the anchors independent. A missing container is "could not run" (exit 2), not "ok" with everything unanchored: losing all anchors must not look like a healthy ledger.
- **Immutability:** production adds a locked, time-based immutability policy on the container, so no one can change or delete a checkpoint during the retention period, and new names can still be created. PARK: the demo leaves the policy unlocked (a locked policy has a minimum retention of one day and would block teardown). Writes already use `If-None-Match: *`, so the store itself never overwrites.

### Checkpoint signing, checkpoint job and the verifier CLI (wave 2B)
- **Projects:** `adapters/CustodyLog.Adapters.Signing` (`LocalEcdsaSigner`, `ManagedKeyChainSigner`, `TrustedKeys`, `LocalKeyFiles`), `adapters/CustodyLog.Adapters.Blob` (`BlobCheckpointStore`, `CheckpointJob`), `adapters/CustodyLog.Adapters.LedgerReader` (`LedgerSnapshotReader`, plain ADO.NET over the `ledger` table, independent of the EF Core model) and `app/CustodyLog.Cli` (`custody`). The job lives next to the store; the worker will host it.
- **Dependencies:** `Azure.Security.KeyVault.Keys` 4.11.0 (in the plan) and `Azure.Identity` 1.21.0 for its credential (`DefaultAzureCredential`, or `ManagedIdentityCredential` with a user-assigned client id). `Microsoft.Data.SqlClient` 6.1.8 as a direct reference of the reader: the version EF Core 10.0.16 already resolves. No `System.CommandLine`: the CLI parses its few options by hand.
- **Managed key signer:** `SignDataAsync(ES256)` hashes locally and sends only the SHA-256 digest; the answer must be ES256 and 64 bytes (P1363) or the signer throws. It is tested only against an in-memory fake of the cryptography client; there is no emulator and no cloud call in tests. One contract suite (verify, tampered bytes and signature, ordinal key id, 64 bytes, issued checkpoint valid) runs against both signers.
- **Key ids** are names, never key URLs (spec section 8): 1..128 characters of `A-Z a-z 0-9 . _ -`, compared ordinally. `custody keygen --out <dir> [--key-id local-dev-1]` writes `<id>.key.pem` (PKCS#8, mode 0600, never overwritten) and `<id>.pub.pem`. `--public-key` and `--private-key` take `[<keyId>=]<path>`; without the prefix the key id is the file name without `.pub.pem`, `.key.pem` or `.pem`. A verifier refuses a private key file.
- **Checkpoint job:** lists the checkpoints first, then reads from one `SNAPSHOT` the head and the stored entry hash at the latest checkpoint seq. It writes nothing when the ledger is empty or the head is the latest checkpoint, and refuses (exit 1 in `custody checkpoint`) when the head is behind the latest checkpoint or the ledger no longer holds that checkpoint's head hash, so a truncated or rewritten history is never signed over. A checkpoint written by a concurrent run between listing and writing is left as it is. The job reads with the verifier login (`SELECT` on `ledger` only).
- **CLI output and exit codes:** the report lines go to stdout exactly as spec section 9 writes them (red for tampering, green for `ok`, yellow for `unanchored` when stdout is a terminal and `NO_COLOR` is unset, or with `--color always`); `--json` prints `{"ok","exitCode","lines"}`. Errors go to stderr as a class and an error number or status code, never a connection string or key. An unusable command line also exits with 2. Options can come from `CUSTODY_*` environment variables.

### ADR: Expiry by scheduled messages, not by polling
- **Decision:** the request transaction writes an `expiry_outbox` row; after commit the worker's dispatcher schedules a Service Bus message for `expiresAt` and marks the row dispatched. The consumer runs the expiry transaction when the message arrives.
- **Why:** the broker keeps the timer, so nothing scans `handovers` for overdue rows on a short interval and expiry latency does not depend on a polling period (spike 4: delivered 30 to 100 ms after the scheduled time). The outbox only has to be read for rows not yet handed to the broker, through a filtered index on `dispatched_at IS NULL`. Polling the handovers table would also work at this volume; scheduled messages are the pattern a real system needs at scale and the reason Service Bus is in the stack.
- **Early delivery:** the database clock decides. A message that arrives before `expiresAt` by `SYSUTCDATETIME()` changes nothing; the consumer schedules a new message for the remaining time plus 1 s (message id `<handoverId>/<n>`), then completes the early one. A handover is never expired early.

### ADR: At least once, made safe by idempotency and duplicate detection
- **Dispatcher:** schedule, then mark. A crash between the two schedules the same handover again on the next pass. The first message for a handover has `MessageId` = the handover id and the queue has duplicate detection, so a second schedule within the window is dropped (spike 4: both calls succeed, one message is delivered). A failed schedule counts `attempts` and the row stays undispatched.
- **Consumer:** peek-lock; the message is completed only after the expiry transaction returned. A crash before completion redelivers it. The expiry transaction is idempotent: a resolved handover (`accepted`, `declined` or already `expired`) or an unknown id is a no-op, and two concurrent expiries are serialised by the head lock and the `rowversion`, so at most one `HandoverExpired` is appended whatever the number of deliveries. A handler that throws leaves the message to be redelivered and, after `MaxDeliveryCount` (10), dead-lettered.
- **Window:** the emulator allows at most 5 minutes of duplicate detection (a larger value stops it from starting); production Service Bus allows up to 7 days and can use a longer window. The window only shortens how long a duplicate schedule is dropped; correctness comes from the idempotent handler.

### ADR: Expiry messages are never cancelled
- **Decision:** accepting or declining a handover does not cancel its scheduled message. The message arrives at `expiresAt` and the handler finds the handover resolved and does nothing.
- **Why:** cancelling needs the sequence number returned at scheduling time, stored and read back in another transaction, and it can still race with delivery. The emulator also cancels unreliably (spike 4: `CancelScheduledMessageAsync` returns, but the message is still delivered) and gives an activated message a new sequence number. The handler has to be idempotent anyway for redeliveries, so a no-op delivery costs one small transaction.

### ADR: A bounded recovery pass for lost expiry messages
- **Problem:** a handler that throws on every delivery (the database down for the whole retry run) gets its message dead-lettered after `MaxDeliveryCount`; the outbox row is already dispatched, so nothing would ever expire the handover.
- **Decision:** the worker runs a recovery pass every `Worker:RecoveryIntervalSeconds` (default 60; 0 turns it off). It reads up to `Worker:RecoveryBatchSize` (default 20) handovers that are still `pending` more than `Worker:RecoveryGraceSeconds` (default 120) after `expiresAt` by the database clock, whose outbox row is dispatched and whose backoff is over, earliest first. For each it sends an expiry message for immediate delivery, then records the attempt in `expiry_outbox` (`recovery_attempts`, `next_recovery_at`; migration `ExpiryRecovery`). The backoff is the grace period doubled per attempt, at most `Worker:RecoveryMaxBackoffSeconds` (default 3600), so a handover whose expiry keeps failing is retried less and less often and one pass never sends more than the batch size.
- **Fresh message id:** `<handoverId>/recovery/<attempt>`. The original id (the handover id) may still be in the duplicate-detection window, which would drop the recovery message silently; a new id per attempt is never mistaken for the lost message, while two workers (or a crash between send and record) sending the same attempt produce the same id and collapse into one message.
- **Safety:** the expiry handler stays the only writer and is idempotent, so a recovery message for a handover accepted or declined in the meantime is a no-op. Undispatched rows are left to the dispatcher. The grace period lets the scheduled message and its redeliveries go first; the pass only adds latency in the failure case.
- **Outcome per message id:** the consumer reports every completed message as `(messageId, handoverId, Expired | NoOp | Rescheduled)`; the worker logs it, and tests and the `expiry` proof scenario register an observer (test-only DI) to assert the outcome of a specific message id and check that the dead-letter subqueue is empty, instead of inferring success from an empty main queue.

### ADR: The checkpoint job verifies before it signs
- **Decision:** the checkpoint job lists the checkpoints, reads one ledger snapshot (`ReadAllAsync`), runs core's verifier with the trusted public keys and signs only when the only finding is `unanchored`, and then the recomputed head of that snapshot (`VerificationReport.VerifiedHead`). Otherwise it writes nothing, returns `VerificationFailed` with the first finding (logged as critical by the worker, `custody checkpoint` prints `not written: ledger verification failed: <finding>` and exits 1). Trusted keys: the public key of a local signer is derived; `Worker:TrustedPublicKeyPaths` (PEM files named `<keyId>.pub.pem`) and `custody checkpoint --public-key` (or `CUSTODY_PUBLIC_KEY`) add more, and a managed key needs its public key there or the worker does not start (`custody checkpoint` exits 2). Earlier keys go there after a rotation. Why: comparing only the latest checkpoint's stored hash signed over an edited earlier row whose stored hashes were intact; a signature over a damaged ledger would anchor the damage. Cost: one full ledger read per run, the same as `custody verify`.

### Worker, service defaults and AppHost (wave 3A)
- **Projects:** `adapters/CustodyLog.Adapters.Broker` (`ExpiryScheduler`, `ExpiryConsumer`, `ExpiryMessages`; no database code), `adapters/CustodyLog.Adapters.Sql/Outbox` (`ExpiryOutboxStore`: read undispatched, mark dispatched, count attempts), `app/CustodyLog.Worker` (generic host: dispatcher, consumer, checkpoint scheduler), `app/CustodyLog.ServiceDefaults`, `app/CustodyLog.Provisioner` (one shot: migrations as the owner, app and verifier logins, local key pair) and `app/CustodyLog.AppHost`.
- **Checkpoint scheduler:** runs the existing `CheckpointJob` at start and every `Worker:CheckpointIntervalSeconds` (default 60; 0 turns it off). Local signer from `Worker:SigningKeyPath` in development, managed key from `Worker:SigningKeyUri` + `Worker:SigningKeyId` otherwise. It reads the ledger with `ConnectionStrings:Verifier` when set (the AppHost sets it), else with the app login. A failed verification is logged as critical and nothing is signed (ADR: The checkpoint job verifies before it signs).
- **Telemetry:** OpenTelemetry logs, metrics and traces, exported over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (the Aspire dashboard sets it). Spans from the `CustodyLog` source: `handover.accept` (API), `handover.expire`, `expiry.dispatch`, `checkpoint.run` (worker); Azure SDK spans are switched on (`Azure.Experimental.EnableActivitySource`). `/health` requests are not traced. New dependencies: `OpenTelemetry.Extensions.Hosting`, `.Exporter.OpenTelemetryProtocol`, `.Instrumentation.AspNetCore`, `.Instrumentation.Http`, `.Instrumentation.Runtime`, all 1.21.0 (latest stable).
- **AppHost:** SQL Server and the Service Bus emulator pinned by digest (spike 4), Azurite 3.38.0 pinned by digest (same image as the test fixture); the emulator uses the same SQL Server container (`WithSqlServer(sql)`). Queue `handover-expiry` with duplicate detection (5 min), lock 1 min, max delivery 10; blob container `checkpoints`. Login passwords are generated Aspire parameters kept in the AppHost user secrets. The API and the worker connect as the app login; the provisioner is the only resource with the owner connection. The dev key pair goes to `app/CustodyLog.AppHost/.keys/` (git-ignored). `CustodyLog.AppHost.slnx` holds only the AppHost; `verify` and CI never build it.
- **Tests** (`tests/CustodyLog.Worker.Tests`, integration solution): the worker host with the same wiring as `Program`, real database, broker emulator and blob emulator. `BrokerFixture` now declares 8 extra queues and hands one to each test, so one test's consumer never takes another test's messages.

### Proof scenarios, proof pack, release and mutation workflow (wave 3B)
- **Stack scenarios** (`double-accept`, `tamper-edit`, `tamper-rewrite`, `expiry`, `trace`): each run starts its own stack through the test fixtures in `tests/CustodyLog.Testing` (database server, broker emulator on that server, blob emulator; pinned digests, random ports and passwords, unique network), one migrated database with the app and verifier logins, and a key pair made by `custody keygen`. The API runs in the runner process on Kestrel at a random loopback port (`WebApplicationFactory.UseKestrel(0)`, the same wiring as its Program; tokens signed with a key generated per run); the worker runs in process through `WorkerHost.ConfigureAsync`; `custody` runs as a child process with its settings in `CUSTODY_*` variables, so the printed commands never show a connection string. Every fixture, the API, the worker and the key folder are registered as cleanups, so a teardown error fails the run. The image references (tag and digest) go to `summary.json` (`imageDigests`); container library logs go to `containers.log` in the run folder (`ContainerLog.Logger` in the fixtures).
- **Oracles:** plain SQL over its own connection (no EF Core model, no custody code) and a plain listing of the checkpoint container. The tamper scenarios compute the expected `custody verify` lines from the checkpoint seqs found in storage, the seq that was edited or where the rewrite starts, and the rules of docs/ledger-encoding.md section 9, and compare them line by line with the CLI output.
- **Checkpoints:** `double-accept` and `expiry` use the worker's checkpoint scheduler (every 2 s) and wait for a checkpoint at the head before verifying. The tamper scenarios turn the scheduler off and run the same job with `custody checkpoint` at seq 3 and 7, so the story and the expected lines do not depend on timing. After its verify step, `tamper-edit` restarts the worker with the scheduler every 1 s, appends one entry through the API and checks that the scheduler's `checkpoint.run` spans report the refusal, the checkpoint blobs are unchanged and `custody checkpoint` exits 1. The seed picks the edited seq (1..7) and the first rewritten seq (4..7).
- **Trace:** the service defaults now trace SQL client calls (`OpenTelemetry.Instrumentation.SqlClient` 1.21.0, stable; query text without parameter values), so the Aspire dashboard shows them too. The `trace` scenario adds the in-memory exporter (`OpenTelemetry.Exporter.InMemory` 1.21.0, proof runner only), sends the accept inside a caller span whose trace id comes from the seed, and writes that trace to `trace.json` (span names, ids, parents, kinds, timing, attributes). No Aspire host and no OTLP collector are needed.
- **Runner:** `ScenarioContext` gives scenarios the run folder (`OutputDirectory`) and `RecordImage`. `ApiProgram` comes through an extern alias, because the runner has its own top-level `Program`. Shared helpers in `proof/scenarios/Support/` and changes to `tests/CustodyLog.Testing/` select all scenarios.
- **Durations** (desk-1, cached images, seed 1): about 25 to 30 s per scenario, `expiry` about 60 s (30 s minimum expiry); `all` about 3 min plus the build. The CI `proof` job keeps its 20 min limit.
- **`mise run proof:pack [--run-tests] [--release] [--name NAME]`** (`scripts/proof-pack.sh`) zips `index.json`, `proof/out/<sha>/**`, TRX reports in `proof/out/<sha>/tests/{unit,integration}` and the newest Stryker report of core into `proof/out/proof-pack-<tag or sha>.zip`. TRX comes from xUnit v3's own reporter (`--report-xunit-trx`); the Microsoft TRX extension (`--report-trx`) would be one more package. It rechecks every summary at pack time, independent of `proof.sh`, against the runner catalog (`CustodyLog.Proof catalog`, built in the pack job; never read from the summaries): exactly one JSON object per file, a run id, the sha, the scenario and seed of its folder, completed and passed, and every assertion the catalog declares, all passed. It fails when a scenario of the catalog or the inventory has no summary, a summary fails that check, or a test folder has no report or a failure. `--release` (used by `release.yml`) also requires `cast.cast` in every scenario run, `trace.json` in every `trace` run and the Stryker report; without it a missing one is listed in `index.json` `notes` (`mode: "local"`). `scripts/test-proof-pack.sh` in `verify` covers each case. Zipping uses `python3 -m zipfile` (no extra tool).
- **`release.yml`** (tags `v*`): `verify` (+ unit TRX), `integration` (TRX), `proof all`, `mutation` (Stryker on core + critical mutant gate), then `pack` downloads the artifacts, runs `proof:pack --release --name <tag>` and creates the release if needed and uploads `proof-pack-<tag>.zip`. Only `pack` has `contents: write`. No tool cache in this workflow (cache poisoning).
- **`mutation.yml`** (on demand only; it was `nightly.yml` with a daily schedule until 2026-12-11, when scheduled workflows were dropped for this demo repo): Stryker on core and `scripts/check-critical-mutants.sh`. `release.yml` runs the same gate before every release.
- **Critical mutant gate:** `gates/critical-mutants.json` is the machine-readable form of the table in `gates/critical-mutants.md`: the score floor and, per critical mutant, file, method (for people), Stryker mutator name and the original and replacement code. The checker matches mutants in the Stryker JSON report on file, mutator, original text (cut from the report's source at the mutant's location) and replacement, never on line numbers. It fails when a critical mutant is not found in the report (code moved or renamed: update the list), when an entry with `"sites": N` (the same check in N places) is found at fewer than N locations, when a matched mutant has any status other than `Killed` exactly (a Timeout is not proof that an assertion caught the change), or when the score (killed + timeout over killed + timeout + survived + no coverage) is below the floor. `scripts/test-critical-mutants.sh` (in `verify`) runs it on small fake reports: surviving, no coverage, ignored, timed out, compile error, missing, a two-site entry found at one site or timed out at one site, and a low score (exit 1 each), and clean reports (exit 0).
- **proof.sh:** asciinema 3.2.1 `convert` refuses `-` as output ("file exists") without `--overwrite`; the replay of headless recordings into the CI log now works.

### Releases come from main only
- `release.yml` starts with a `tag is on main` job: every other job needs it, and it fails unless the tagged commit is reachable from `origin/main`. A tag on an unmerged branch never builds or publishes a proof pack.
- A tag ruleset on `refs/tags/v*` blocks updating, force-moving and deleting release tags, so a published proof pack always points at the commit it was built from. Creating new tags stays allowed.

## Spikes

### Spike 4: Service Bus emulator scheduled messages: PASS
- Image: emulator 2.0.1 (digest above) on SQL Server 2022 CU28; repeated on SQL Server 2025 CU11 with the same result.
- `ScheduleMessageAsync` for +5, +10, +15, +20 and +30 s: no message arrived early; all arrived 32-92 ms after the scheduled time (two runs).
- Duplicate detection on `MessageId` works for scheduled sends: a second schedule with the same id succeeds but only one message is delivered. Maximum duplicate-detection window in the emulator is 5 minutes.
- `CancelScheduledMessageAsync` returns without error but the message is still delivered. The design never cancels; the expiry handler is idempotent.
- The emulator assigns a new sequence number on delivery: key handling on `MessageId`, never on the sequence number.
- Testcontainers.ServiceBus 4.17.0 pins by digest through the builder constructor, can reuse an existing SQL Server container on a shared network, and needs `WithAcceptLicenseAgreement(true)`. Startup about 35 s with cached images.
- Aspire 17.0.1: `RunAsEmulator(e => e.WithSqlServer(sql))` backs the emulator with the app's SQL Server (3 containers: SQL Server, emulator, Azurite). `Aspire.Hosting.Testing` started the AppHost headless, healthy after 46 s, a 5 s scheduled message arrived 140 ms late, and dispose removed all containers.

## Rejected agent changes
