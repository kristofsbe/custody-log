namespace CustodyLog.Proof;

/// <summary>Seeded randomness, cleanup registration and the assertion log for one scenario run.</summary>
internal sealed class ScenarioContext
{
    /// <summary>Assertion recorded (failed) for each cleanup that throws.</summary>
    public const string CleanupAssertion = "cleanup";

    /// <summary>Assertion recorded (failed) when the scenario throws.</summary>
    public const string CrashAssertion = "scenario completed without exception";

    /// <summary>Assertion recorded (failed) when the recorded names differ from the catalog.</summary>
    public const string CatalogAssertion = "assertions match catalog";

    /// <summary>Names only the runner records; a scenario never declares them.</summary>
    public static IReadOnlySet<string> RunnerAssertions { get; } =
        new HashSet<string>(
            [CleanupAssertion, CrashAssertion, CatalogAssertion],
            StringComparer.Ordinal
        );

    private readonly List<AssertionOutcome> _assertions = [];
    private readonly Stack<Func<ValueTask>> _cleanups = new();
    private readonly SortedDictionary<string, string> _images = new(StringComparer.Ordinal);

    public ScenarioContext(int seed, string outputDirectory)
    {
        Seed = seed;
        Random = new Random(seed);
        OutputDirectory = outputDirectory;
    }

    public int Seed { get; }

    /// <summary>proof/out/&lt;sha&gt;/&lt;scenario&gt;/&lt;seed&gt;/: extra artifacts (for example trace.json) go here.</summary>
    public string OutputDirectory { get; }

    /// <summary>Container images the run started, name to pinned reference (tag and digest); written to summary.json.</summary>
    public IReadOnlyDictionary<string, string> ImageDigests => _images;

    /// <summary>Records a container image the scenario started.</summary>
    public void RecordImage(string name, string reference) => _images[name] = reference;

    /// <summary>The only source of randomness a scenario may use.</summary>
    public Random Random { get; }

    public IReadOnlyList<AssertionOutcome> Assertions => _assertions;

    /// <summary>Records one invariant check. Scenarios keep going after a failed check.</summary>
    public void Check(string name, bool passed, string detail) =>
        _assertions.Add(new AssertionOutcome(name, passed, detail));

    /// <summary>
    /// Disposes <paramref name="resource"/> after the scenario, also when it throws. Cleanups run last
    /// registered first; a cleanup that throws fails the run.
    /// </summary>
    public void RegisterCleanup(IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        _cleanups.Push(resource.DisposeAsync);
    }

    /// <inheritdoc cref="RegisterCleanup(IAsyncDisposable)"/>
    public void RegisterCleanup(Func<ValueTask> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        _cleanups.Push(cleanup);
    }

    /// <summary>Runs every registered cleanup (LIFO); each exception becomes a failed <c>cleanup</c> assertion.</summary>
    internal async Task RunCleanupAsync()
    {
        while (_cleanups.TryPop(out var cleanup))
        {
            try
            {
                await cleanup();
            }
#pragma warning disable CA1031 // Every teardown error is recorded as a failed assertion, never swallowed.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Check(CleanupAssertion, false, ex.ToString());
            }
        }
    }
}

/// <summary>One row of the invariant table.</summary>
internal sealed record AssertionOutcome(string Name, bool Passed, string Detail);
