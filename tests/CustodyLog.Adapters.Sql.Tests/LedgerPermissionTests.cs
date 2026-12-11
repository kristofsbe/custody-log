using CustodyLog.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>Least privilege: the app login can append but never change the ledger; the verifier can only read it.</summary>
public sealed class LedgerPermissionTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AppLoginCanAppendToTheLedger()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();

        var first = await TestData.AppendAsync(app, Guid.NewGuid(), Ct);
        var second = await TestData.AppendAsync(app, Guid.NewGuid(), Ct);

        Assert.Equal(1, first.Seq);
        Assert.Equal(2, second.Seq);
        Assert.Equal(first.EntryHash, second.PrevHash);
        var head = await app.LedgerHead.SingleAsync(Ct);
        Assert.Equal(2L, head.Seq);
        Assert.Equal(second.EntryHash, head.EntryHash);
    }

    [Theory]
    [InlineData(
        "UPDATE ledger SET actor = N'someone-else' WHERE seq = 1",
        SqlErrors.PermissionDenied
    )]
    [InlineData("DELETE FROM ledger WHERE seq = 1", SqlErrors.PermissionDenied)]
    [InlineData("TRUNCATE TABLE ledger", SqlErrors.ObjectNotFoundOrNoPermission)]
    [InlineData(
        "DISABLE TRIGGER ledger_append_only ON ledger",
        SqlErrors.ObjectNotFoundOrNoPermission
    )]
    [InlineData(
        "ALTER TABLE ledger NOCHECK CONSTRAINT ALL",
        SqlErrors.ObjectNotFoundOrNoPermission
    )]
    [InlineData(
        "INSERT INTO ledger_head (id, seq, entry_hash) VALUES (1, 0, 0x00)",
        SqlErrors.PermissionDenied
    )]
    [InlineData("DELETE FROM ledger_head", SqlErrors.PermissionDenied)]
    [InlineData("DELETE FROM items", SqlErrors.PermissionDenied)]
    [InlineData("DELETE FROM handovers", SqlErrors.PermissionDenied)]
    public async Task AppLoginCannotChangeHistory(string sql, int expectedError)
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using (var app = db.CreateAppContext())
        {
            await TestData.AppendAsync(app, Guid.NewGuid(), Ct);
        }

        var error = await Assert.ThrowsAsync<SqlException>(() =>
            CustodyDatabase.ExecuteAsync(db.AppConnectionString, sql, Ct)
        );

        Assert.Equal(expectedError, error.Number);
        Assert.Equal(
            1,
            await CustodyDatabase.ScalarAsync<int>(
                db.AdminConnectionString,
                "SELECT COUNT(*) AS Value FROM ledger WHERE actor = N'officer-ana'",
                Ct
            )
        );
    }

    [Fact]
    public async Task VerifierLoginCanReadTheLedgerOnly()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using (var app = db.CreateAppContext())
        {
            await TestData.AppendAsync(app, Guid.NewGuid(), Ct);
        }

        await using var verifier = db.CreateVerifierContext();
        Assert.Equal(1, await verifier.Ledger.CountAsync(Ct));

        foreach (
            var sql in new[]
            {
                "SELECT COUNT(*) AS Value FROM ledger_head",
                "SELECT COUNT(*) AS Value FROM items",
                "SELECT COUNT(*) AS Value FROM handovers",
                "SELECT COUNT(*) AS Value FROM expiry_outbox",
            }
        )
        {
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                CustodyDatabase.ScalarAsync<int>(db.VerifierConnectionString, sql, Ct)
            );
            Assert.Equal(SqlErrors.PermissionDenied, error.Number);
        }

        foreach (
            var sql in new[]
            {
                "INSERT INTO ledger (seq, format_version, kind, item_id, actor, occurred_at, payload_json, prev_hash, entry_hash)"
                    + " VALUES (99, 1, 'ItemRegistered', NEWID(), N'x', SYSUTCDATETIME(), N'{}', 0x01, 0x02)",
                "UPDATE ledger SET actor = N'x'",
                "DELETE FROM ledger",
            }
        )
        {
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                CustodyDatabase.ExecuteAsync(db.VerifierConnectionString, sql, Ct)
            );
            Assert.Equal(SqlErrors.PermissionDenied, error.Number);
        }
    }

    [Fact]
    public async Task LoginsHoldNoRoleBeyondTheirOwn()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        // custody_app, custody_verifier, db_owner, db_datareader, db_datawriter, db_ddladmin, sysadmin
        const string Roles = """
            SELECT CONCAT(
                IS_ROLEMEMBER('custody_app'), IS_ROLEMEMBER('custody_verifier'), IS_ROLEMEMBER('db_owner'),
                IS_ROLEMEMBER('db_datareader'), IS_ROLEMEMBER('db_datawriter'), IS_ROLEMEMBER('db_ddladmin'),
                IS_SRVROLEMEMBER('sysadmin')) AS Value
            """;

        Assert.Equal(
            "1000000",
            await CustodyDatabase.ScalarAsync<string>(db.AppConnectionString, Roles, Ct)
        );
        Assert.Equal(
            "0100000",
            await CustodyDatabase.ScalarAsync<string>(db.VerifierConnectionString, Roles, Ct)
        );
    }
}
