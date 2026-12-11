using System.Globalization;
using System.Net;
using CustodyLog.Testing;

namespace CustodyLog.Api.Tests;

/// <summary>
/// The core claim: of N parallel accepts by distinct eligible unit members on one handover, exactly one wins.
/// All N requests are built first and released together from an async barrier; each runs its own
/// transaction on its own connection (the app login). Several rounds, each with its own seed for the
/// member names and the start order. Seed: <c>CUSTODY_TEST_SEED</c> or a printed random one.
/// </summary>
public sealed class ConcurrentAcceptTests(DatabaseFixture server)
{
    private const int Callers = 16;
    private const int Rounds = 5;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExactlyOneOfSixteenParallelAcceptsWins()
    {
        var baseSeed = TestSeed.Get();
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor("officer-ana");

        for (var round = 0; round < Rounds; round++)
        {
            var seed = baseSeed + round;
            var random = new Random(seed);
            var (itemId, handoverId) = await Api.NewRequestAsync(ana);
            var members = Enumerable
                .Range(0, Callers)
                .Select(i => $"clerk-{seed}-{i:D2}")
                .OrderBy(_ => random.Next())
                .ToList();
            var clients = members.Select(m => host.ClientFor(m, [Api.Unit])).ToList();

            var ready = 0;
            var start = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var allReady = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var calls = clients
                .Select(client =>
                    Task.Run(
                        async () =>
                        {
                            if (Interlocked.Increment(ref ready) == Callers)
                            {
                                allReady.SetResult();
                            }

                            await start.Task;
                            return await Api.AcceptAsync(client, handoverId);
                        },
                        Ct
                    )
                )
                .ToList();
            await allReady.Task;
            start.SetResult();
            var responses = await Task.WhenAll(calls);
            clients.ForEach(c => c.Dispose());

            var winners = responses.Where(r => r.Status == HttpStatusCode.OK).ToList();
            var losers = responses
                .Where(r =>
                    r.Status == HttpStatusCode.Conflict
                    && r.ProblemType == ProblemTypes.AlreadyResolved
                    && r.Text("resolution") == "accepted"
                )
                .Count();
            var ledger = await Api.LedgerAsync(host);
            var accepts = ledger
                .Where(e =>
                    e.Kind == "HandoverAccepted"
                    && e.PayloadJson.Contains(handoverId.ToString(), StringComparison.Ordinal)
                )
                .ToList();
            var item = await Api.GetAsync(ana, $"/items/{itemId}");
            var holder = item.Body.GetProperty("holder").GetProperty("personId").GetString();
            TestContext.Current.TestOutputHelper?.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"round {round} seed {seed}: 200 x {winners.Count}, 409 already-resolved x {losers}, HandoverAccepted entries {accepts.Count}, holder {holder}"
                )
            );

            Assert.Single(winners);
            Assert.Equal(Callers - 1, losers);
            var entry = Assert.Single(accepts);
            var winner = winners[0].Text("resolvedBy");
            Assert.Equal(winner, entry.Actor);
            Assert.Equal(winner, holder);
            Assert.Contains(winner, members);
            Assert.True(Api.Verify(ledger).IsOk);
        }
    }
}

/// <summary>Test seeds: <c>CUSTODY_TEST_SEED</c> when set, otherwise random; always printed.</summary>
internal static class TestSeed
{
    public static int Get()
    {
        var configured = Environment.GetEnvironmentVariable("CUSTODY_TEST_SEED");
        var seed = int.TryParse(
            configured,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value
        )
            ? value
            : System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 1_000_000);
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed} (set CUSTODY_TEST_SEED={seed} to repeat)"
            )
        );
        return seed;
    }
}
