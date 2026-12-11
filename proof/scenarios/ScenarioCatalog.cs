namespace CustodyLog.Proof;

/// <summary>
/// Every proof scenario, the paths it covers and the assertions it must record.
/// Must list exactly the names in proof/scenarios/inventory.txt (checked in verify).
/// </summary>
internal static class ScenarioCatalog
{
    /// <summary>Changes under these prefixes can affect any scenario: PR proof runs select all.</summary>
    public static IReadOnlyList<string> SelectsAll { get; } =
    [
        "core/",
        "adapters/",
        "app/",
        "proof/runner/",
        "proof/scenarios/ScenarioCatalog.cs",
        "proof/scenarios/inventory.txt",
        "proof/scenarios/Support/",
        "tests/CustodyLog.Testing/",
    ];

    /// <summary>
    /// Changes under these prefixes cannot change what a scenario does. A PR that only touches these
    /// runs <c>smoke</c>. Any path in neither list nor a scenario's <c>Covers</c> selects all.
    /// </summary>
    public static IReadOnlyList<string> SelectsNone { get; } =
    [
        "docs/",
        "lint/",
        "tests/CustodyLog.Architecture.Tests/",
        "tests/CustodyLog.Core.Tests/",
        "AGENTS.md",
        "LICENSE",
        "README.md",
    ];

    public static IReadOnlyList<CatalogEntry> All { get; } =
    [
        new(
            new Scenarios.DoubleAccept(),
            Covers: ["proof/scenarios/DoubleAccept.cs"],
            Assertions:
            [
                Scenarios.DoubleAccept.TwoAccepts,
                Scenarios.DoubleAccept.EightAccepts,
                Scenarios.DoubleAccept.OneLedgerEntry,
                Scenarios.DoubleAccept.WinnerHolds,
                Scenarios.DoubleAccept.VerifyOk,
            ]
        ),
        new(
            new Scenarios.TamperEdit(),
            Covers: ["proof/scenarios/TamperEdit.cs"],
            Assertions:
            [
                Scenarios.TamperEdit.Untouched,
                Scenarios.TamperEdit.CheckpointsMatch,
                Scenarios.TamperEdit.TriggerBlocks,
                Scenarios.TamperEdit.EditLocated,
            ]
        ),
        new(
            new Scenarios.TamperRewrite(),
            Covers: ["proof/scenarios/TamperRewrite.cs"],
            Assertions:
            [
                Scenarios.TamperRewrite.Untouched,
                Scenarios.TamperRewrite.Consistent,
                Scenarios.TamperRewrite.Mismatch,
            ]
        ),
        new(
            new Scenarios.Smoke(),
            Covers: ["proof/scenarios/Smoke.cs"],
            Assertions:
            [
                "core encodes vector 'item-registered' to the reference encoding and entryHash",
                "core appends the golden chain to the reference head hash",
                "verifier: intact chain with checkpoints at 3 and 8",
                "verifier locates a seeded edit of one row's actor",
            ]
        ),
    ];
}
