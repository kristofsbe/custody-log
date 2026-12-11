namespace CustodyLog.Proof;

/// <summary>A scenario plus what it covers and which assertions every run of it must record.</summary>
/// <param name="Scenario">The scenario.</param>
/// <param name="Covers">
/// Repository path prefixes (a directory ending in <c>/</c> or a file) whose changes select this
/// scenario in PR proof runs (scripts/proof-select.sh).
/// </param>
/// <param name="Assertions">
/// Assertion names a run must record. A run that misses one (for example a scenario that returns
/// after its first check) or records an undeclared one fails.
/// </param>
internal sealed record CatalogEntry(
    IScenario Scenario,
    IReadOnlyList<string> Covers,
    IReadOnlyList<string> Assertions
)
{
    public string Name => Scenario.Name;
}
