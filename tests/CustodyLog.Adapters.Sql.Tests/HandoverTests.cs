using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Testing;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>Handover invariants the database enforces on its own (all as the app login).</summary>
public sealed class HandoverTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SecondPendingHandoverForTheSameItemIsRejected()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        var item = await TestData.RegisterItemAsync(app, Ct);
        app.Handovers.Add(TestData.PendingHandover(item.Id, item.HolderSinceSeq));
        await app.SaveChangesAsync(Ct);

        await using var other = db.CreateAppContext();
        other.Handovers.Add(TestData.PendingHandover(item.Id, item.HolderSinceSeq));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync(Ct));

        Assert.Equal(SqlErrors.UniqueIndex, TestData.SqlErrorNumber(error));
        Assert.Contains(
            CustodySchema.OnePendingHandoverPerItemIndex,
            error.InnerException!.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task NewPendingHandoverAfterTheLastOneWasResolvedIsAccepted()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        var item = await TestData.RegisterItemAsync(app, Ct);
        var first = TestData.PendingHandover(item.Id, item.HolderSinceSeq);
        app.Handovers.Add(first);
        await app.SaveChangesAsync(Ct);

        Resolve(first, HandoverStatus.Declined, resolutionSeq: item.HolderSinceSeq + 1);
        await app.SaveChangesAsync(Ct);
        app.Handovers.Add(TestData.PendingHandover(item.Id, item.HolderSinceSeq + 1));
        await app.SaveChangesAsync(Ct);

        var statuses = await app
            .Handovers.Where(h => h.ItemId == item.Id)
            .Select(h => h.Status)
            .OrderBy(s => s)
            .ToListAsync(Ct);
        // Ordered by the stored text: declined < pending.
        Assert.Equal([HandoverStatus.Declined, HandoverStatus.Pending], statuses);
    }

    [Fact]
    public async Task SecondConcurrentResolutionFailsOnTheRowVersion()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        Guid handoverId;
        long requestSeq;
        await using (var setup = db.CreateAppContext())
        {
            var item = await TestData.RegisterItemAsync(setup, Ct);
            var handover = TestData.PendingHandover(item.Id, item.HolderSinceSeq);
            setup.Handovers.Add(handover);
            await setup.SaveChangesAsync(Ct);
            (handoverId, requestSeq) = (handover.Id, handover.RequestSeq);
        }

        await using var first = db.CreateAppContext();
        await using var second = db.CreateAppContext();
        var seenByFirst = await first.Handovers.SingleAsync(h => h.Id == handoverId, Ct);
        var seenBySecond = await second.Handovers.SingleAsync(h => h.Id == handoverId, Ct);
        Assert.Equal(seenByFirst.RowVersion, seenBySecond.RowVersion);

        Resolve(seenByFirst, HandoverStatus.Accepted, requestSeq + 1, by: "officer-ben");
        await first.SaveChangesAsync(Ct);
        Resolve(seenBySecond, HandoverStatus.Accepted, requestSeq + 2, by: "officer-cy");

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
        await using var check = db.CreateAppContext();
        var stored = await check.Handovers.SingleAsync(h => h.Id == handoverId, Ct);
        Assert.Equal(("officer-ben", requestSeq + 1), (stored.ResolvedBy, stored.ResolutionSeq));
        Assert.NotEqual(seenBySecond.RowVersion, stored.RowVersion);
    }

    [Fact]
    public async Task RequestLedgerEntryAndOutboxRowCommitTogether()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        var item = await TestData.RegisterItemAsync(app, Ct);

        var handoverId = await RequestHandoverAsync(app, item, commit: true);

        await using var check = db.CreateAppContext();
        Assert.True(await check.Handovers.AnyAsync(h => h.Id == handoverId, Ct));
        var outbox = await check.ExpiryOutbox.SingleAsync(o => o.HandoverId == handoverId, Ct);
        Assert.Equal(
            (TestData.At.AddDays(1), (DateTime?)null, 0),
            (outbox.DueAt, outbox.DispatchedAt, outbox.Attempts)
        );
        Assert.Equal(DateTimeKind.Utc, outbox.DueAt.Kind);
        Assert.Equal(2, (await check.LedgerHead.SingleAsync(Ct)).Seq);
    }

    [Fact]
    public async Task RequestLedgerEntryAndOutboxRowRollBackTogether()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        var item = await TestData.RegisterItemAsync(app, Ct);

        var handoverId = await RequestHandoverAsync(app, item, commit: false);

        await using var check = db.CreateAppContext();
        Assert.False(await check.Handovers.AnyAsync(h => h.Id == handoverId, Ct));
        Assert.False(await check.ExpiryOutbox.AnyAsync(o => o.HandoverId == handoverId, Ct));
        Assert.Equal(1, await check.Ledger.CountAsync(Ct));
        Assert.Equal(1, (await check.LedgerHead.SingleAsync(Ct)).Seq);
    }

    [Fact]
    public async Task FailingOutboxRowRollsBackTheRequest()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        var item = await TestData.RegisterItemAsync(app, Ct);

        await using (var transaction = await app.Database.BeginTransactionAsync(Ct))
        {
            var handover = TestData.PendingHandover(item.Id, item.HolderSinceSeq + 1);
            app.Handovers.Add(handover);
            app.ExpiryOutbox.Add(
                new ExpiryOutboxRow
                {
                    HandoverId = handover.Id,
                    DueAt = handover.ExpiresAt,
                    Attempts = -1,
                }
            );
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => app.SaveChangesAsync(Ct));
            Assert.Equal(SqlErrors.ConstraintConflict, TestData.SqlErrorNumber(error));
        }

        await using var check = db.CreateAppContext();
        Assert.False(await check.Handovers.AnyAsync(Ct));
        Assert.False(await check.ExpiryOutbox.AnyAsync(Ct));
    }

    [Theory]
    [InlineData("status = 'lost'")]
    [InlineData("to_kind = 'team'")]
    [InlineData("to_kind = 'person', to_id = N'officer-ana'")]
    [InlineData("expires_at = requested_at")]
    [InlineData("status = 'accepted'")]
    [InlineData("resolved_at = SYSUTCDATETIME()")]
    [InlineData(
        "status = 'accepted', resolved_at = SYSUTCDATETIME(), resolved_by = N'officer-ben', resolution_seq = 1"
    )]
    public async Task CheckConstraintsRejectInvalidHandovers(string set)
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        var item = await TestData.RegisterItemAsync(app, Ct);
        var handover = TestData.PendingHandover(item.Id, item.HolderSinceSeq);
        app.Handovers.Add(handover);
        await app.SaveChangesAsync(Ct);

        var error = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
            CustodyDatabase.ExecuteAsync(
                db.AppConnectionString,
                $"UPDATE handovers SET {set} WHERE id = '{handover.Id}'",
                Ct
            )
        );

        Assert.Equal(SqlErrors.ConstraintConflict, error.Number);
    }

    [Fact]
    public async Task IdentitiesAreComparedOrdinallyAndCaseSensitively()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        var lower = await TestData.RegisterItemAsync(app, Ct, holder: "officer-ana");
        var upper = await TestData.RegisterItemAsync(app, Ct, holder: "Officer-Ana");

        Assert.Equal(
            [lower.Id],
            await app.Items.Where(i => i.Holder == "officer-ana").Select(i => i.Id).ToListAsync(Ct)
        );
        Assert.Equal(
            [upper.Id],
            await app.Items.Where(i => i.Holder == "Officer-Ana").Select(i => i.Id).ToListAsync(Ct)
        );
        Assert.Equal(1, await app.Ledger.CountAsync(r => r.Actor == "Officer-Ana", Ct));
        Assert.Equal(0, await app.Ledger.CountAsync(r => r.Actor == "OFFICER-ANA", Ct));

        // A request from officer-ana to the person Officer-Ana is not a request to oneself.
        var toOtherPerson = TestData.PendingHandover(lower.Id, lower.HolderSinceSeq);
        toOtherPerson.ToKind = HandoverTargetKind.Person;
        toOtherPerson.ToId = "Officer-Ana";
        app.Handovers.Add(toOtherPerson);
        await app.SaveChangesAsync(Ct);
        Assert.Equal(0, await app.Handovers.CountAsync(h => h.ToId == "officer-ana", Ct));

        Assert.Equal(
            6,
            await CustodyDatabase.ScalarAsync<int>(
                db.AdminConnectionString,
                $"""
                SELECT COUNT(*) AS Value FROM sys.columns
                WHERE collation_name = '{CustodySchema.IdentityCollation}'
                  AND (object_id = OBJECT_ID('dbo.ledger') AND name IN ('kind', 'actor')
                    OR object_id = OBJECT_ID('dbo.items') AND name = 'holder'
                    OR object_id = OBJECT_ID('dbo.handovers') AND name IN ('from_person', 'to_id', 'resolved_by'))
                """,
                Ct
            )
        );
    }

    /// <summary>One request transaction: handover row, HandoverRequested entry and expiry outbox row.</summary>
    private static async Task<Guid> RequestHandoverAsync(
        CustodyDbContext app,
        ItemRow item,
        bool commit
    )
    {
        await using var transaction = await app.Database.BeginTransactionAsync(Ct);
        var handover = TestData.PendingHandover(item.Id, item.HolderSinceSeq + 1);
        var entry = await LedgerAppender.StageAppendAsync(
            app,
            head => TestData.Entry(head, item.Id),
            Ct
        );
        Assert.Equal(handover.RequestSeq, entry.Seq);
        app.Handovers.Add(handover);
        app.ExpiryOutbox.Add(
            new ExpiryOutboxRow { HandoverId = handover.Id, DueAt = handover.ExpiresAt }
        );
        await app.SaveChangesAsync(Ct);
        if (commit)
        {
            await transaction.CommitAsync(Ct);
        }
        else
        {
            await transaction.RollbackAsync(Ct);
        }

        return handover.Id;
    }

    private static void Resolve(
        HandoverRow handover,
        HandoverStatus status,
        long resolutionSeq,
        string by = "officer-ben"
    )
    {
        handover.Status = status;
        handover.ResolvedAt = TestData.At.AddHours(1);
        handover.ResolvedBy = by;
        handover.ResolutionSeq = resolutionSeq;
    }
}
