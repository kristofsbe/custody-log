namespace CustodyLog.Proof;

/// <summary>A proof scenario. Implementations live in proof/scenarios and are listed in ScenarioCatalog.</summary>
internal interface IScenario
{
    /// <summary>Name used on the command line and in the output path.</summary>
    string Name { get; }

    /// <summary>Drives the system and records assertions on <paramref name="context"/>.</summary>
    Task RunAsync(ScenarioContext context, CancellationToken cancellationToken);
}
