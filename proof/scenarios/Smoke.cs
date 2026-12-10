using System.Security.Cryptography;
using CustodyLog.Core;

namespace CustodyLog.Proof.Scenarios;

/// <summary>No containers. Proves the runner, the seed and the core reference are wired end to end.</summary>
internal sealed class Smoke : IScenario
{
    // FIPS 180-2, appendix B.1: SHA-256("abc").
    private const string Sha256OfAbc =
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    public string Name => "smoke";

    public Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var abc = Hex.Encode(SHA256.HashData("abc"u8));
        context.Check("core hex of SHA-256('abc') matches FIPS 180-2", abc == Sha256OfAbc, abc);

        var bytes = new byte[32];
        context.Random.NextBytes(bytes);
        var text = Hex.Encode(bytes);
        var roundTrips = Hex.TryDecode(text, out var decoded) && decoded.SequenceEqual(bytes);
        context.Check("core hex round-trips seeded bytes", roundTrips, text);

        context.Check(
            "core hex rejects uppercase input",
            !Hex.TryDecode("AB", out _),
            "TryDecode(\"AB\") must be false"
        );

        return Task.CompletedTask;
    }
}
