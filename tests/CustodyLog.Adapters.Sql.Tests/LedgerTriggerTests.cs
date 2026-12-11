using CustodyLog.Testing;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>
/// The INSTEAD OF trigger stops even sa from editing the ledger by accident, but an admin can switch it off.
/// That is the premise of proof scenario 2: database controls alone are not enough, the hash chain is.
/// </summary>
public sealed class LedgerTriggerTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string CountOriginal =
        "SELECT COUNT(*) AS Value FROM ledger WHERE seq = 1 AND actor = N'officer-ana'";

    [Theory]
    [InlineData("UPDATE ledger SET actor = N'someone-else' WHERE seq = 1")]
    [InlineData("DELETE FROM ledger WHERE seq = 1")]
    [InlineData("DELETE FROM ledger")]
    public async Task TriggerRejectsUpdateAndDeleteBySa(string sql)
    {
        var db = await SeededAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() =>
            CustodyDatabase.ExecuteAsync(db.AdminConnectionString, sql, Ct)
        );

        Assert.Equal(CustodySchema.AppendOnlyErrorNumber, error.Number);
        Assert.Equal(
            1,
            await CustodyDatabase.ScalarAsync<int>(db.AdminConnectionString, CountOriginal, Ct)
        );
    }

    [Fact]
    public async Task SaCanEditTheLedgerAfterDisablingTheTrigger()
    {
        var db = await SeededAsync();

        await CustodyDatabase.ExecuteAsync(
            db.AdminConnectionString,
            "DISABLE TRIGGER ledger_append_only ON ledger",
            Ct
        );
        var changed = await CustodyDatabase.ExecuteAsync(
            db.AdminConnectionString,
            "UPDATE ledger SET actor = N'someone-else' WHERE seq = 1",
            Ct
        );

        Assert.Equal(1, changed);
        Assert.Equal(
            0,
            await CustodyDatabase.ScalarAsync<int>(db.AdminConnectionString, CountOriginal, Ct)
        );
        Assert.Equal(
            "someone-else",
            await CustodyDatabase.ScalarAsync<string>(
                db.AdminConnectionString,
                "SELECT actor AS Value FROM ledger WHERE seq = 1",
                Ct
            )
        );
    }

    [Fact]
    public async Task TriggerIsEnabledAfterMigration()
    {
        var db = await server.CreateDatabaseAsync(Ct);

        Assert.Equal(
            "INSTEAD OF DELETE,UPDATE",
            await CustodyDatabase.ScalarAsync<string>(
                db.AdminConnectionString,
                """
                SELECT CONCAT(
                    CASE WHEN t.is_instead_of_trigger = 1 THEN 'INSTEAD OF ' ELSE 'AFTER ' END,
                    STRING_AGG(e.type_desc, ',') WITHIN GROUP (ORDER BY e.type_desc)) AS Value
                FROM sys.triggers t
                JOIN sys.trigger_events e ON e.object_id = t.object_id
                WHERE t.name = 'ledger_append_only' AND t.parent_id = OBJECT_ID('dbo.ledger') AND t.is_disabled = 0
                GROUP BY t.is_instead_of_trigger
                """,
                Ct
            )
        );
    }

    private async Task<CustodyDatabase> SeededAsync()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using var app = db.CreateAppContext();
        await TestData.AppendAsync(app, Guid.NewGuid(), Ct);
        return db;
    }
}
