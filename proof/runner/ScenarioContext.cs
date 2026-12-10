namespace CustodyLog.Proof;

/// <summary>Seeded randomness and the assertion log for one scenario run.</summary>
internal sealed class ScenarioContext
{
    private readonly List<AssertionOutcome> _assertions = [];

    public ScenarioContext(int seed)
    {
        Seed = seed;
        Random = new Random(seed);
    }

    public int Seed { get; }

    /// <summary>The only source of randomness a scenario may use.</summary>
    public Random Random { get; }

    public IReadOnlyList<AssertionOutcome> Assertions => _assertions;

    /// <summary>Records one invariant check. Scenarios keep going after a failed check.</summary>
    public void Check(string name, bool passed, string detail) =>
        _assertions.Add(new AssertionOutcome(name, passed, detail));
}

/// <summary>One row of the invariant table.</summary>
internal sealed record AssertionOutcome(string Name, bool Passed, string Detail);
