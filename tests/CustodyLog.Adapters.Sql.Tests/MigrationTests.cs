using System.Text.RegularExpressions;
using CustodyLog.Adapters.Sql.Provisioning;
using CustodyLog.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>Migrations build the whole schema from an empty database and can run again without effect.</summary>
public sealed partial class MigrationTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string SchemaFingerprint = """
        SELECT CONCAT_WS('|',
            (SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.tables WHERE is_ms_shipped = 0),
            (SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.check_constraints),
            (SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.indexes
                WHERE is_unique = 1 AND OBJECTPROPERTY(object_id, 'IsMsShipped') = 0 AND name IS NOT NULL),
            (SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.triggers WHERE is_disabled = 0),
            (SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.database_principals
                WHERE type = 'R' AND name LIKE 'custody[_]%'),
            (SELECT snapshot_isolation_state_desc COLLATE DATABASE_DEFAULT FROM sys.databases WHERE name = DB_NAME()),
            (SELECT CONCAT(COUNT(*), ':', MIN(seq)) FROM ledger_head)) AS Value
        """;

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline)]
    private static partial Regex BatchSeparator();

    [Fact]
    public void ModelHasNoChangesMissingFromTheMigrations()
    {
        using var context = CustodyDatabase.CreateContext("Server=unused;Database=unused");
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task MigrationsBuildTheSchemaFromAnEmptyDatabase()
    {
        var db = await server.CreateEmptyDatabaseAsync(Ct);
        await using var admin = db.CreateAdminContext();

        await admin.Database.MigrateAsync(Ct);

        Assert.Equal(
            admin.Database.GetMigrations(),
            await admin.Database.GetAppliedMigrationsAsync(Ct)
        );
        Assert.Equal(
            ExpectedFingerprint,
            await CustodyDatabase.ScalarAsync<string>(
                db.AdminConnectionString,
                SchemaFingerprint,
                Ct
            )
        );
    }

    [Fact]
    public async Task MigratingAgainChangesNothing()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        await using (var app = db.CreateAppContext())
        {
            await TestData.AppendAsync(app, Guid.NewGuid(), Ct);
        }

        await using var admin = db.CreateAdminContext();
        Assert.Empty(await admin.Database.GetPendingMigrationsAsync(Ct));
        await admin.Database.MigrateAsync(Ct);

        Assert.Equal(
            ExpectedFingerprint.Replace("1:0", "1:1", StringComparison.Ordinal),
            await CustodyDatabase.ScalarAsync<string>(
                db.AdminConnectionString,
                SchemaFingerprint,
                Ct
            )
        );
    }

    [Fact]
    public async Task IdempotentScriptCanRunTwice()
    {
        var db = await server.CreateEmptyDatabaseAsync(Ct);
        await using var admin = db.CreateAdminContext();
        var script = admin
            .GetService<IMigrator>()
            .GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
        var batches = BatchSeparator()
            .Split(script)
            .Where(batch => !string.IsNullOrWhiteSpace(batch))
            .ToList();

        for (var run = 0; run < 2; run++)
        {
            foreach (var batch in batches)
            {
                await CustodyDatabase.ExecuteAsync(db.AdminConnectionString, batch, Ct);
            }
        }

        Assert.Empty(await admin.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(
            ExpectedFingerprint,
            await CustodyDatabase.ScalarAsync<string>(
                db.AdminConnectionString,
                SchemaFingerprint,
                Ct
            )
        );
    }

    [Fact]
    public async Task ProvisioningAgainRotatesPasswordsAndKeepsRoles()
    {
        var db = await server.CreateDatabaseAsync(Ct);
        var newApp = db.AppLogin with { Password = Secrets.NewPassword() };
        var newVerifier = db.VerifierLogin with { Password = Secrets.NewPassword() };

        await LoginProvisioner.ProvisionAsync(db.AdminConnectionString, newApp, newVerifier, Ct);

        var oldPassword = await Assert.ThrowsAsync<SqlException>(() =>
            CustodyDatabase.ScalarAsync<int>(db.AppConnectionString, "SELECT 1 AS Value", Ct)
        );
        Assert.Equal(SqlErrors.LoginFailed, oldPassword.Number);
        var withNewPassword = new SqlConnectionStringBuilder(db.AppConnectionString)
        {
            Password = newApp.Password,
        };
        Assert.Equal(
            1,
            await CustodyDatabase.ScalarAsync<int>(
                withNewPassword.ConnectionString,
                "SELECT IS_ROLEMEMBER('custody_app') AS Value",
                Ct
            )
        );
    }

    [Fact]
    public async Task ProvisioningBeforeMigrationsFails()
    {
        var db = await server.CreateEmptyDatabaseAsync(Ct);

        var error = await Assert.ThrowsAsync<SqlException>(() =>
            LoginProvisioner.ProvisionAsync(
                db.AdminConnectionString,
                db.AppLogin,
                db.VerifierLogin,
                Ct
            )
        );

        Assert.Equal(51001, error.Number);
    }

    private const string ExpectedFingerprint =
        "__EFMigrationsHistory,expiry_outbox,handovers,items,ledger,ledger_head"
        + "|ck_expiry_outbox_attempts,ck_expiry_outbox_recovery_attempts,ck_handovers_expiry,ck_handovers_not_to_self,"
        + "ck_handovers_resolution,"
        + "ck_handovers_seq,ck_handovers_status,ck_handovers_to_kind,ck_items_case_ref_length,"
        + "ck_items_description_length,ck_items_holder_length,ck_items_holder_since_seq,ck_ledger_actor_length,"
        + "ck_ledger_format_version,ck_ledger_head_seq,ck_ledger_head_single_row,ck_ledger_kind_length,"
        + "ck_ledger_payload_json,ck_ledger_seq"
        + "|PK___EFMigrationsHistory,pk_expiry_outbox,pk_handovers,pk_items,pk_ledger,pk_ledger_head,"
        + "ux_handovers_item_pending,ux_ledger_entry_hash,ux_ledger_prev_hash"
        + "|ledger_append_only"
        + "|custody_app,custody_verifier"
        + "|ON"
        + "|1:0";
}
