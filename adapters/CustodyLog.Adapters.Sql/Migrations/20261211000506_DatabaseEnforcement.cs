using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CustodyLog.Adapters.Sql.Migrations
{
    /// <summary>
    /// Database-level enforcement (hand-written):
    /// snapshot reads for the verifier, the append-only trigger on <c>ledger</c>, and the two
    /// least-privilege roles. Logins and users are created by <c>Provisioning/LoginProvisioner</c>.
    /// Statements that must be first in a batch run through EXEC, so the idempotent script works too.
    /// </summary>
    public partial class DatabaseEnforcement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The verifier reads one consistent snapshot of the ledger without blocking appends.
            // ALTER DATABASE cannot run inside a transaction; the statement is idempotent.
            migrationBuilder.Sql(
                "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;",
                suppressTransaction: true
            );

            // Last line of defence against an UPDATE or DELETE that passed the permission check
            // (an owner or sysadmin). Such a login can disable it; the hash chain and the signed
            // checkpoints exist for that case.
            migrationBuilder.Sql(
                """
                EXEC(N'CREATE TRIGGER [dbo].[ledger_append_only] ON [dbo].[ledger]
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 51000, N''ledger is append-only: UPDATE and DELETE are rejected'', 1;
                END');
                """
            );

            migrationBuilder.Sql(
                """
                CREATE ROLE [custody_app];
                CREATE ROLE [custody_verifier];

                -- Ledger: append and read, never change. The DENYs also hold if a broader GRANT is added later.
                GRANT SELECT, INSERT ON [dbo].[ledger] TO [custody_app];
                DENY UPDATE, DELETE, ALTER ON [dbo].[ledger] TO [custody_app];

                -- Head: read and move the single row; never add or remove rows.
                GRANT SELECT, UPDATE ON [dbo].[ledger_head] TO [custody_app];
                DENY INSERT, DELETE, ALTER ON [dbo].[ledger_head] TO [custody_app];

                -- State tables: rows are created and updated, never deleted.
                GRANT SELECT, INSERT, UPDATE ON [dbo].[items] TO [custody_app];
                GRANT SELECT, INSERT, UPDATE ON [dbo].[handovers] TO [custody_app];
                GRANT SELECT, INSERT, UPDATE ON [dbo].[expiry_outbox] TO [custody_app];

                -- Verifier: read the ledger, nothing else.
                GRANT SELECT ON [dbo].[ledger] TO [custody_verifier];
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DECLARE @sql nvarchar(max) = N'';
                SELECT @sql += N'ALTER ROLE ' + QUOTENAME(r.name) + N' DROP MEMBER ' + QUOTENAME(m.name) + N';'
                FROM sys.database_role_members rm
                JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
                JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
                WHERE r.name IN (N'custody_app', N'custody_verifier');
                EXEC sys.sp_executesql @sql;
                DROP ROLE [custody_verifier];
                DROP ROLE [custody_app];
                """
            );

            migrationBuilder.Sql("DROP TRIGGER [dbo].[ledger_append_only];");

            migrationBuilder.Sql(
                "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION OFF;",
                suppressTransaction: true
            );
        }
    }
}
