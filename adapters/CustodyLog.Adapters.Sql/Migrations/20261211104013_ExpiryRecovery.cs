using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CustodyLog.Adapters.Sql.Migrations
{
    /// <inheritdoc />
    public partial class ExpiryRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "next_recovery_at",
                table: "expiry_outbox",
                type: "datetime2(6)",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "recovery_attempts",
                table: "expiry_outbox",
                type: "int",
                nullable: false,
                defaultValue: 0
            );

            migrationBuilder.AddCheckConstraint(
                name: "ck_expiry_outbox_recovery_attempts",
                table: "expiry_outbox",
                sql: "[recovery_attempts] >= 0"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_expiry_outbox_recovery_attempts",
                table: "expiry_outbox"
            );

            migrationBuilder.DropColumn(name: "next_recovery_at", table: "expiry_outbox");

            migrationBuilder.DropColumn(name: "recovery_attempts", table: "expiry_outbox");
        }
    }
}
