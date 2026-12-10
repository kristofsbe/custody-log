# Decisions

Short records of decisions, spikes and rejected changes. Newest last within each section.

## ADRs

### Foundation (step 0)
- **Toolchain via mise.** .NET SDK 10.0.405 (latest 10.0.4xx at step 0; `global.json` pins the same version with `rollForward: latestPatch`), ast-grep 0.51.3, gitleaks 8.30.1, actionlint 1.7.12, zizmor 1.33.1, asciinema 3.2.1 (`aqua:asciinema/asciinema`). CSharpier 1.4.2 and Stryker.NET 5.2.0 are local .NET tools.
- **shellcheck 0.12.0 pinned in mise (addition).** actionlint runs shellcheck on `run:` blocks only when it is on PATH; pinning it makes local and CI results the same. `verify` also runs it on `scripts/*.sh`.
- **Tests on Microsoft.Testing.Platform.** xunit.v3 4.0.4 depends on `xunit.v3.mtp-v2`; `global.json` selects the MTP runner for `dotnet test`.
- **Banned APIs** via BannedApiAnalyzers 5.6.0 as a `GlobalPackageReference`, so every project (canaries included) gets it. Besides the clock properties, the unseeded `Random` constructor and `Random.Shared` are banned in all projects: every random choice must come from a logged seed.
- **Core boundary canary is built through a project reference.** `lint/canaries/CoreBoundary` must compile so ArchUnitNET can inspect it, so the architecture test project references it. It is not in `CustodyLog.slnx` and nothing ships it. The banned-API canary is never part of any build except the one in `verify` that must fail, with RS0030 on exactly the lines marked `// RS0030` and one marked line per `BannedSymbols.txt` entry (catches a missing analyzer, a mistyped symbol ID, a dropped ban and a ban without a canary line).
- **Proof scenarios are listed explicitly** in `proof/scenarios/ScenarioCatalog.cs` (no reflection), so adding a scenario is a change in the gate-guarded path.
- **Gate guard covers more than the minimum list (addition).** Besides `.github/**`, `lint/rules/**`, `proof/scenarios/**`, `**/stryker-config.json`, `BannedSymbols.txt`, `.editorconfig` and `gates/**`, it also gates all of `lint/**` (rule tests and canaries), `sgconfig.yml`, `Directory.Build.props`, `mise.toml`, `scripts/verify.sh` and `scripts/canary-*`, since editing those can switch a gate off too. Renames count on both sides.
- **`.editorconfig` lowers two `latest-all` rules:** CA2007 everywhere (no SynchronizationContext in console, ASP.NET Core or test hosts); CA5394 in `tests/` and `proof/` only (seeded `Random` is required for reproducible runs).

## Spikes

## Rejected agent changes
