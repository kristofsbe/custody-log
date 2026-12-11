using System.Globalization;
using System.Net;
using CustodyLog.Testing;

namespace CustodyLog.Api.Tests;

/// <summary>
/// Seeded property: after any sequence of API operations (register, request, accept, decline, and the
/// expiry handler) by random callers, the stored ledger verifies with core's <c>ChainVerifier</c>, every
/// successful operation appended exactly one entry, every refused one appended nothing, and the actor of
/// each entry is the subject of the token that made the call. 30 runs x 20 operations on one database;
/// the seed is printed (<c>CUSTODY_TEST_SEED</c> repeats a run).
/// </summary>
public sealed class ChainPropertyTests(DatabaseFixture server)
{
    private const int Runs = 30;
    private const int OperationsPerRun = 20;

    private static readonly (string Sub, string[] Units)[] People =
    [
        ("officer-ana", []),
        ("Officer-Ana", []),
        ("officer-cy", ["forensic-lab"]),
        ("clerk-ben", [Api.Unit]),
        ("clerk-eve", [Api.Unit, "forensic-lab"]),
    ];

    private static readonly string[] Units = [Api.Unit, "forensic-lab", "Evidence-Room"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnySequenceOfOperationsLeavesAValidChainWithTheCallerAsActor()
    {
        var seed = TestSeed.Get();
        var random = new Random(seed);
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        var clients = People.ToDictionary(
            p => p.Sub,
            p => host.ClientFor(p.Sub, p.Units),
            StringComparer.Ordinal
        );
        var items = new List<Guid>();
        var handovers = new List<Guid>();
        var appended = 0;

        try
        {
            for (var run = 0; run < Runs; run++)
            {
                var expectedActors = new List<string>();
                var startSeq = (await Api.LedgerAsync(host)).Count;
                for (var op = 0; op < OperationsPerRun; op++)
                {
                    var (sub, _) = People[random.Next(People.Length)];
                    var client = clients[sub];
                    var choice = items.Count == 0 ? 0 : random.Next(6);
                    ApiResponse? response = null;
                    switch (choice)
                    {
                        case 0:
                            response = await Api.RegisterAsync(client, $"CASE-{run}-{op}");
                            if (response.Status == HttpStatusCode.Created)
                            {
                                items.Add(response.Id());
                            }

                            break;
                        case 1:
                        case 2:
                            var toUnit = random.Next(2) == 0;
                            response = await Api.RequestAsync(
                                client,
                                items[random.Next(items.Count)],
                                toUnit ? "unit" : "person",
                                toUnit
                                    ? Units[random.Next(Units.Length)]
                                    : People[random.Next(People.Length)].Sub
                            );
                            if (response.Status == HttpStatusCode.Created)
                            {
                                handovers.Add(response.Id());
                            }

                            break;
                        case 3:
                        case 4:
                            if (handovers.Count == 0)
                            {
                                break;
                            }

                            var handoverId = handovers[random.Next(handovers.Count)];
                            response =
                                random.Next(3) == 0
                                    ? await Api.DeclineAsync(client, handoverId)
                                    : await Api.AcceptAsync(client, handoverId);
                            break;
                        default:
                            if (handovers.Count == 0)
                            {
                                break;
                            }

                            // The expiry handler: requests last at least 30 s, so it is never due here.
                            var commands = host.Commands(out var context);
                            await using (context)
                            {
                                var expired = await commands.ExpireHandoverAsync(
                                    handovers[random.Next(handovers.Count)],
                                    Ct
                                );
                                Assert.IsNotType<Core.Handovers.ExpireGranted>(expired.Decision);
                            }

                            break;
                    }

                    if (response is null)
                    {
                        continue;
                    }

                    Assert.True(
                        (int)response.Status is 200 or 201 or 400 or 403 or 409,
                        $"seed {seed} run {run} op {op}: unexpected {(int)response.Status} {response.Body}"
                    );
                    if ((int)response.Status is 200 or 201)
                    {
                        expectedActors.Add(sub);
                    }
                }

                var ledger = await Api.LedgerAsync(host);
                var report = Api.Verify(ledger);
                Assert.True(
                    report.IsOk,
                    $"seed {seed} run {run}: {string.Join("; ", report.Lines)}"
                );
                Assert.Equal(expectedActors, ledger.Skip(startSeq).Select(e => e.Actor));
                appended += expectedActors.Count;
            }
        }
        finally
        {
            foreach (var client in clients.Values)
            {
                client.Dispose();
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed}: {Runs} runs x {OperationsPerRun} operations, {appended} entries appended, chain ok"
            )
        );
        Assert.Equal(appended, (await Api.LedgerAsync(host)).Count);
    }
}
