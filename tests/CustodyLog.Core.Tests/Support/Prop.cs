using System.Globalization;
using System.Security.Cryptography;
using CsCheck;

namespace CustodyLog.Core.Tests.Support;

/// <summary>
/// Seeded property runner. Every property runs the same number of iterations on each fixed seed and on one
/// random seed drawn per test run; the random seed is written to the test output, and any failure names its
/// seed and iteration. Set <c>CUSTODY_PROPERTY_SEED</c> to replay a seed as the random one.
/// </summary>
internal static class Prop
{
    /// <summary>Iterations per seed for pure code (codec, canonical JSON, verifier, rules).</summary>
    public const int PureRuns = 10_000;

    /// <summary>
    /// Optional cap on iterations per seed (<c>CUSTODY_PROPERTY_MAX_RUNS</c>), used only by mutation testing,
    /// which runs the suite once per mutant. Normal runs and CI never set it.
    /// </summary>
    private static readonly int? MaxRuns = int.TryParse(
        Environment.GetEnvironmentVariable("CUSTODY_PROPERTY_MAX_RUNS"),
        NumberStyles.None,
        CultureInfo.InvariantCulture,
        out var cap
    )
        ? cap
        : null;

    /// <summary>Seeds that run on every test run.</summary>
    public static IReadOnlyList<ulong> FixedSeeds { get; } = [1UL, 20_261_211UL];

    /// <summary>The random seed of this test run.</summary>
    public static ulong RandomSeed { get; } = ChooseRandomSeed();

    /// <summary>Every seed of this run: the fixed seeds, then the random seed.</summary>
    public static IEnumerable<ulong> AllSeeds => [.. FixedSeeds, RandomSeed];

    /// <summary>
    /// Runs <paramref name="property"/> on <paramref name="runsPerSeed"/> generated values for each seed.
    /// Returns the total number of runs.
    /// </summary>
    public static int ForAll<T>(
        Gen<T> gen,
        Action<T> property,
        int runsPerSeed = PureRuns,
        Func<T, string>? print = null
    )
    {
        ArgumentNullException.ThrowIfNull(gen);
        ArgumentNullException.ThrowIfNull(property);
        runsPerSeed = Math.Min(runsPerSeed, MaxRuns ?? runsPerSeed);
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"property seeds: fixed {string.Join(", ", FixedSeeds)}; random {RandomSeed} (replay with CUSTODY_PROPERTY_SEED={RandomSeed}); {runsPerSeed} runs per seed"
            )
        );

        var total = 0;
        foreach (var seed in AllSeeds)
        {
            var pcg = new PCG(1, seed);
            for (var i = 0; i < runsPerSeed; i++)
            {
                var value = gen.Generate(pcg, null!, out _);
                try
                {
                    property(value);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var shown = print is null ? Check.Print(value) : print(value);
                    throw new PropertyFailedException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"property failed: seed {seed} ({(FixedSeeds.Contains(seed) ? "fixed" : "random")}), iteration {i}; replay with CUSTODY_PROPERTY_SEED={seed}\ninput: {shown}\n{ex.Message}"
                        ),
                        ex
                    );
                }

                total++;
            }
        }

        output?.WriteLine(string.Create(CultureInfo.InvariantCulture, $"runs: {total}"));
        return total;
    }

    private static ulong ChooseRandomSeed()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("CUSTODY_PROPERTY_SEED");
        if (
            ulong.TryParse(
                fromEnvironment,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var replay
            )
        )
        {
            return replay;
        }

        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        var seed = BitConverter.ToUInt64(bytes);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"CustodyLog.Core.Tests random property seed: {seed}"
            )
        );
        return seed;
    }
}

/// <summary>A property failed; the message names the seed and iteration.</summary>
internal sealed class PropertyFailedException : Exception
{
    public PropertyFailedException() { }

    public PropertyFailedException(string message)
        : base(message) { }

    public PropertyFailedException(string message, Exception inner)
        : base(message, inner) { }
}
