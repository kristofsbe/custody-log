using System.Data.Common;
using System.Net;
using CustodyLog.Testing;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CustodyLog.Api.Tests;

/// <summary>
/// The double-accept race made deterministic: both accept transactions are held right after each has read the
/// handover as pending, then released together. The parallel test (<see cref="ConcurrentAcceptTests"/>) only
/// makes this interleaving likely; here it happens every run, so the rowversion guard is what decides.
/// </summary>
public sealed class AcceptBarrierTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoAcceptsThatBothReadPendingYieldOneWinnerAndOneAlreadyResolved()
    {
        var barrier = new HandoverReadBarrier(parties: 2);
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct), barrier);
        using var ana = host.ClientFor("officer-ana");
        using var ben = host.ClientFor("clerk-ben", [Api.Unit]);
        using var cy = host.ClientFor("clerk-cy", [Api.Unit]);
        var (itemId, handoverId) = await Api.NewRequestAsync(ana);

        barrier.Arm();
        var responses = await Task.WhenAll(
                Api.AcceptAsync(ben, handoverId),
                Api.AcceptAsync(cy, handoverId)
            )
            .WaitAsync(TimeSpan.FromSeconds(60), Ct);

        // Both transactions read the pending handover before either decided; the loser read it once more
        // after its update hit the changed rowversion and the transaction ran again.
        Assert.Equal(2, barrier.Paused);
        Assert.Equal(3, barrier.Reads);

        var winner = Assert.Single(responses, r => r.Status == HttpStatusCode.OK);
        var loser = Assert.Single(responses, r => r.Status != HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Conflict, loser.Status);
        Assert.Equal(ProblemTypes.AlreadyResolved, loser.ProblemType);
        Assert.Equal("accepted", loser.Text("resolution"));

        var ledger = await Api.LedgerAsync(host);
        var accepts = ledger
            .Where(e =>
                e.Kind == "HandoverAccepted"
                && e.PayloadJson.Contains(handoverId.ToString(), StringComparison.Ordinal)
            )
            .ToList();
        var entry = Assert.Single(accepts);
        Assert.Equal(winner.Text("resolvedBy"), entry.Actor);
        var item = await Api.GetAsync(ana, $"/items/{itemId}");
        Assert.Equal(
            entry.Actor,
            item.Body.GetProperty("holder").GetProperty("personId").GetString()
        );
        Assert.True(Api.Verify(ledger).IsOk);
    }

    /// <summary>
    /// Test-only EF Core interceptor (registered by <see cref="ApiHost"/>, never by the API's Program). Once armed,
    /// it counts the handover reads made inside a transaction (the read an accept decides on) and holds the
    /// first <c>parties</c> of them, after their rows were read, until all of them have arrived.
    /// </summary>
    private sealed class HandoverReadBarrier(int parties) : DbCommandInterceptor
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        private readonly TaskCompletionSource _allArrived = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _armed;
        private int _reads;

        /// <summary>Handover reads inside a transaction since <see cref="Arm"/>.</summary>
        public int Reads => Volatile.Read(ref _reads);

        /// <summary>Reads that were held at the barrier.</summary>
        public int Paused => Math.Min(Reads, parties);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command,
            DataReaderClosingEventData eventData,
            InterceptionResult result
        )
        {
            if (
                Volatile.Read(ref _armed) == 1
                && command.Transaction is not null
                && command.CommandText.Contains("FROM [handovers]", StringComparison.Ordinal)
            )
            {
                var arrival = Interlocked.Increment(ref _reads);
                if (arrival == parties)
                {
                    _allArrived.TrySetResult();
                }

                if (arrival <= parties)
                {
                    await _allArrived.Task.WaitAsync(Timeout);
                }
            }

            return result;
        }
    }
}
