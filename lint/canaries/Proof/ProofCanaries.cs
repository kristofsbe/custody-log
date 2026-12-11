namespace CustodyLog.Proof.Canaries;

// Known-bad scenarios for scripts/test-proof.sh, compiled into the runner only in the ProofCanaries
// configuration. Each one but canary-pass must make `scripts/proof.sh` fail; canary-pass shows the
// others fail for the stated reason and not because the canary setup is broken.

/// <summary>The canary catalog; same rules as proof/scenarios/ScenarioCatalog.cs.</summary>
internal static class CanaryCatalog
{
    private static readonly string[] TwoChecks = ["first check", "second check"];

    public static IReadOnlyList<CatalogEntry> All { get; } =
    [
        Entry(new CanaryPass()),
        Entry(new CanaryExitEarly()),
        Entry(new CanaryCrash()),
        Entry(new CanaryThrows()),
        Entry(new CanaryPartial()),
        Entry(new CanaryUndeclared()),
        Entry(new CanaryCleanupThrows()),
    ];

    private static CatalogEntry Entry(IScenario scenario) =>
        new(scenario, Covers: ["lint/canaries/Proof/"], Assertions: TwoChecks);

    internal static void BothChecks(ScenarioContext context)
    {
        context.Check("first check", true, "canary");
        context.Check("second check", true, "canary");
    }
}

/// <summary>Records both checks; two cleanups prove they run last registered first. Must pass.</summary>
internal sealed class CanaryPass : IScenario
{
    public string Name => "canary-pass";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var order = new List<string>();
        context.RegisterCleanup(() =>
        {
            order.Add("registered first");
            return order is ["registered last", "registered first"]
                ? ValueTask.CompletedTask
                : throw new InvalidOperationException(
                    $"cleanup order was [{string.Join(", ", order)}]"
                );
        });
        context.RegisterCleanup(() =>
        {
            order.Add("registered last");
            return ValueTask.CompletedTask;
        });
        CanaryCatalog.BothChecks(context);
        return Task.CompletedTask;
    }
}

/// <summary>Exits the process with code 0 before the runner writes its final summary.</summary>
internal sealed class CanaryExitEarly : IScenario
{
    public string Name => "canary-exit-early";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CanaryCatalog.BothChecks(context);
        Environment.Exit(0);
        return Task.CompletedTask;
    }
}

/// <summary>Crashes the process (no exception handler runs).</summary>
internal sealed class CanaryCrash : IScenario
{
    public string Name => "canary-crash";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CanaryCatalog.BothChecks(context);
        Environment.FailFast("canary-crash: deliberate crash");
        return Task.CompletedTask;
    }
}

/// <summary>Throws after both checks passed.</summary>
internal sealed class CanaryThrows : IScenario
{
    public string Name => "canary-throws";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CanaryCatalog.BothChecks(context);
        throw new InvalidOperationException("canary-throws: deliberate exception");
    }
}

/// <summary>Returns after its first check; every recorded check passed.</summary>
internal sealed class CanaryPartial : IScenario
{
    public string Name => "canary-partial";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Check("first check", true, "canary");
        return Task.CompletedTask;
    }
}

/// <summary>Records a check the catalog does not declare.</summary>
internal sealed class CanaryUndeclared : IScenario
{
    public string Name => "canary-undeclared";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CanaryCatalog.BothChecks(context);
        context.Check("not in the catalog", true, "canary");
        return Task.CompletedTask;
    }
}

/// <summary>All checks pass but a cleanup throws.</summary>
internal sealed class CanaryCleanupThrows : IScenario
{
    public string Name => "canary-cleanup-throws";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
#pragma warning disable CA2000 // Ownership passes to the context, which disposes it after the run.
        context.RegisterCleanup(new FailingResource());
#pragma warning restore CA2000
        CanaryCatalog.BothChecks(context);
        return Task.CompletedTask;
    }

    private sealed class FailingResource : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            throw new InvalidOperationException("canary-cleanup-throws: deliberate teardown error");
    }
}
