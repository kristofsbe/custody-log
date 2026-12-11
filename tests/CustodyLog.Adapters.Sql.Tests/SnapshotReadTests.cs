using System.Data;
using CustodyLog.Testing;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>The verifier reads one consistent snapshot of the ledger and never blocks or waits for appends.</summary>
public sealed class SnapshotReadTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VerifierSnapshotIsStableWhileAppendsCommit()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using (var seed = db.CreateAppContext())
        {
            await TestData.AppendAsync(seed, Guid.NewGuid(), Ct);
        }

        await using var verifier = db.CreateVerifierContext();
        await using var snapshot = await verifier.Database.BeginTransactionAsync(
            IsolationLevel.Snapshot,
            Ct
        );
        Assert.Equal(1, await verifier.Ledger.CountAsync(Ct));

        // An append commits while the snapshot is open: not blocked by the reader.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using (var app = db.CreateAppContext())
        {
            await TestData.AppendAsync(app, Guid.NewGuid(), timeout.Token);
        }

        Assert.Equal([1L], await verifier.Ledger.Select(r => r.Seq).ToListAsync(Ct));
        await snapshot.CommitAsync(Ct);
        Assert.Equal(
            [1L, 2L],
            await verifier.Ledger.OrderBy(r => r.Seq).Select(r => r.Seq).ToListAsync(Ct)
        );
    }

    [Fact]
    public async Task VerifierSnapshotDoesNotWaitForAnOpenAppend()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using (var seed = db.CreateAppContext())
        {
            await TestData.AppendAsync(seed, Guid.NewGuid(), Ct);
        }

        await using var app = db.CreateAppContext();
        await using var append = await app.Database.BeginTransactionAsync(Ct);
        await LedgerAppender.StageAppendAsync(
            app,
            head => TestData.Entry(head, Guid.NewGuid()),
            Ct
        );
        await app.SaveChangesAsync(Ct);

        // The append holds its locks; a snapshot reader sees the last committed state without waiting.
        await using var verifier = db.CreateVerifierContext();
        verifier.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        await using (await verifier.Database.BeginTransactionAsync(IsolationLevel.Snapshot, Ct))
        {
            Assert.Equal(
                [1L],
                await verifier.Ledger.OrderBy(r => r.Seq).Select(r => r.Seq).ToListAsync(Ct)
            );
        }

        await append.CommitAsync(Ct);
    }
}
