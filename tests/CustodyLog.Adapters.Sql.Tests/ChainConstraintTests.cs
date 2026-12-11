using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>One global chain: the database rejects a fork, and the head row serializes appends.</summary>
public sealed class ChainConstraintTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void GenesisHashIsSha256OfTheGenesisString() =>
        Assert.Equal(
            SHA256.HashData(Encoding.ASCII.GetBytes("custody-log/genesis/v1")),
            CustodySchema.GenesisHash.ToArray()
        );

    [Fact]
    public async Task EmptyLedgerHeadIsSeqZeroAndGenesis()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();

        var head = await app.LedgerHead.SingleAsync(Ct);

        Assert.Equal(0, head.Seq);
        Assert.Equal(CustodySchema.GenesisHash.ToArray(), head.EntryHash.ToArray());
    }

    [Fact]
    public async Task SecondEntryWithTheSameSeqIsRejected()
    {
        var (db, first) = await SeededAsync();
        await using var app = db.CreateAppContext();

        app.Ledger.Add(
            Fork(first, seq: first.Seq, prevHash: Hash("other-prev"), entryHash: Hash("other"))
        );
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => app.SaveChangesAsync(Ct));

        Assert.Equal(SqlErrors.UniqueConstraint, TestData.SqlErrorNumber(error));
    }

    [Fact]
    public async Task SecondEntryWithTheSamePrevHashIsRejected()
    {
        var (db, first) = await SeededAsync();
        await using var app = db.CreateAppContext();

        // A fork: a second successor of genesis under a new seq.
        app.Ledger.Add(
            Fork(first, seq: first.Seq + 1, prevHash: first.PrevHash, entryHash: Hash("fork"))
        );
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => app.SaveChangesAsync(Ct));

        Assert.Equal(SqlErrors.UniqueIndex, TestData.SqlErrorNumber(error));
    }

    [Fact]
    public async Task SecondEntryWithTheSameEntryHashIsRejected()
    {
        var (db, first) = await SeededAsync();
        await using var app = db.CreateAppContext();

        app.Ledger.Add(
            Fork(first, seq: first.Seq + 1, prevHash: first.EntryHash, entryHash: first.EntryHash)
        );
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => app.SaveChangesAsync(Ct));

        Assert.Equal(SqlErrors.UniqueIndex, TestData.SqlErrorNumber(error));
    }

    [Theory]
    [InlineData("seq = 0")]
    [InlineData("kind = ''")]
    [InlineData("actor = N''")]
    [InlineData("payload_json = N'not json'")]
    [InlineData("payload_json = N'[]'")]
    [InlineData("format_version = 0")]
    public async Task CheckConstraintsRejectInvalidRows(string fault)
    {
        var db = await server.CreateDatabaseAsync(Ct);
        var columns = new Dictionary<string, string>
        {
            ["seq"] = "1",
            ["format_version"] = "1",
            ["kind"] = "'ItemRegistered'",
            ["item_id"] = "NEWID()",
            ["actor"] = "N'officer-ana'",
            ["occurred_at"] = "SYSUTCDATETIME()",
            ["payload_json"] = "N'{}'",
            ["prev_hash"] = "0x01",
            ["entry_hash"] = "0x02",
        };
        ArgumentNullException.ThrowIfNull(fault);
        var parts = fault.Split(" = ", 2);
        columns[parts[0]] = parts[1];

        var error = await Assert.ThrowsAsync<SqlException>(() =>
            CustodyDatabase.ExecuteAsync(
                db.AppConnectionString,
                $"INSERT INTO ledger ({string.Join(", ", columns.Keys)}) VALUES ({string.Join(", ", columns.Values)})",
                Ct
            )
        );

        Assert.Equal(SqlErrors.ConstraintConflict, error.Number);
    }

    [Theory]
    [InlineData(1, SqlErrors.UniqueConstraint)]
    [InlineData(2, SqlErrors.ConstraintConflict)]
    public async Task LedgerHeadCannotBeDuplicated(int id, int expectedError)
    {
        var db = await server.CreateDatabaseAsync(Ct);

        // sa, so the permission check does not hide the constraint.
        var error = await Assert.ThrowsAsync<SqlException>(() =>
            CustodyDatabase.ExecuteAsync(
                db.AdminConnectionString,
                $"INSERT INTO ledger_head (id, seq, entry_hash) VALUES ({id}, 0, 0x00)",
                Ct
            )
        );

        Assert.Equal(expectedError, error.Number);
        Assert.Equal(
            1,
            await CustodyDatabase.ScalarAsync<int>(
                db.AdminConnectionString,
                "SELECT COUNT(*) AS Value FROM ledger_head",
                Ct
            )
        );
    }

    [Fact]
    public async Task ParallelAppendsFormOneUnbrokenChain()
    {
        const int Appenders = 8;
        const int AppendsEach = 5;
        var db = await server.CreateDatabaseAsync(Ct);

        await Task.WhenAll(
            Enumerable
                .Range(0, Appenders)
                .Select(_ =>
                    Task.Run(
                        async () =>
                        {
                            for (var i = 0; i < AppendsEach; i++)
                            {
                                await using var app = db.CreateAppContext();
                                await TestData.AppendAsync(app, Guid.NewGuid(), Ct);
                            }
                        },
                        Ct
                    )
                )
        );

        await using var verifier = db.CreateVerifierContext();
        var rows = await verifier.Ledger.OrderBy(r => r.Seq).ToListAsync(Ct);
        Assert.Equal(
            Enumerable.Range(1, Appenders * AppendsEach).Select(i => (long)i),
            rows.Select(r => r.Seq)
        );
        var expectedPrev = ImmutableArray.Create(CustodySchema.GenesisHash);
        foreach (var row in rows)
        {
            Assert.Equal(expectedPrev, row.PrevHash);
            expectedPrev = row.EntryHash;
        }

        await using var admin = db.CreateAdminContext();
        var head = await admin.LedgerHead.SingleAsync(Ct);
        Assert.Equal(rows[^1].Seq, head.Seq);
        Assert.Equal(rows[^1].EntryHash, head.EntryHash);
    }

    [Fact]
    public async Task AppendOutsideATransactionIsRefused()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LedgerAppender.StageAppendAsync(app, head => TestData.Entry(head, Guid.NewGuid()), Ct)
        );
    }

    private async Task<(CustodyDatabase Db, LedgerRow First)> SeededAsync()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        return (db, await TestData.AppendAsync(app, Guid.NewGuid(), Ct));
    }

    private static ImmutableArray<byte> Hash(string text) =>
        [.. SHA256.HashData(Encoding.UTF8.GetBytes(text))];

    private static LedgerRow Fork(
        LedgerRow template,
        long seq,
        ImmutableArray<byte> prevHash,
        ImmutableArray<byte> entryHash
    ) =>
        new()
        {
            Seq = seq,
            FormatVersion = template.FormatVersion,
            Kind = template.Kind,
            ItemId = Guid.NewGuid(),
            Actor = template.Actor,
            OccurredAt = template.OccurredAt,
            PayloadJson = template.PayloadJson,
            PrevHash = prevHash,
            EntryHash = entryHash,
        };
}
