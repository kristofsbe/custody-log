namespace CustodyLog.Proof;

/// <summary>Every proof scenario. `mise run proof all` runs this list.</summary>
internal static class ScenarioCatalog
{
    public static IReadOnlyList<IScenario> All { get; } = [new Scenarios.Smoke()];
}
