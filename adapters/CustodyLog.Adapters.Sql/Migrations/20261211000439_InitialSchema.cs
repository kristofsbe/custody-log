using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CustodyLog.Adapters.Sql.Migrations
{
    /// <inheritdoc />
    public partial class InitialSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    description = table.Column<string>(
                        type: "nvarchar(400)",
                        maxLength: 400,
                        nullable: false
                    ),
                    case_ref = table.Column<string>(
                        type: "varchar(50)",
                        unicode: false,
                        maxLength: 50,
                        nullable: false
                    ),
                    holder = table.Column<string>(
                        type: "nvarchar(128)",
                        maxLength: 128,
                        nullable: false,
                        collation: "Latin1_General_100_BIN2"
                    ),
                    holder_since_seq = table.Column<long>(type: "bigint", nullable: false),
                    registered_at = table.Column<DateTime>(type: "datetime2(6)", nullable: false),
                    row_version = table.Column<byte[]>(
                        type: "rowversion",
                        rowVersion: true,
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_items", x => x.id);
                    table.CheckConstraint("ck_items_case_ref_length", "LEN([case_ref]) >= 1");
                    table.CheckConstraint("ck_items_description_length", "LEN([description]) >= 1");
                    table.CheckConstraint("ck_items_holder_length", "LEN([holder]) >= 1");
                    table.CheckConstraint("ck_items_holder_since_seq", "[holder_since_seq] >= 1");
                }
            );

            migrationBuilder.CreateTable(
                name: "ledger",
                columns: table => new
                {
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    format_version = table.Column<byte>(type: "tinyint", nullable: false),
                    kind = table.Column<string>(
                        type: "varchar(64)",
                        unicode: false,
                        maxLength: 64,
                        nullable: false,
                        collation: "Latin1_General_100_BIN2"
                    ),
                    item_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    actor = table.Column<string>(
                        type: "nvarchar(128)",
                        maxLength: 128,
                        nullable: false,
                        collation: "Latin1_General_100_BIN2"
                    ),
                    occurred_at = table.Column<DateTime>(type: "datetime2(6)", nullable: false),
                    payload_json = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    prev_hash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    entry_hash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ledger", x => x.seq);
                    table.CheckConstraint("ck_ledger_actor_length", "LEN([actor]) >= 1");
                    table.CheckConstraint("ck_ledger_format_version", "[format_version] >= 1");
                    table.CheckConstraint(
                        "ck_ledger_kind_length",
                        "DATALENGTH([kind]) BETWEEN 1 AND 64"
                    );
                    table.CheckConstraint(
                        "ck_ledger_payload_json",
                        "ISJSON([payload_json], OBJECT) = 1"
                    );
                    table.CheckConstraint("ck_ledger_seq", "[seq] >= 1");
                }
            );

            migrationBuilder.CreateTable(
                name: "ledger_head",
                columns: table => new
                {
                    id = table.Column<byte>(type: "tinyint", nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    entry_hash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    row_version = table.Column<byte[]>(
                        type: "rowversion",
                        rowVersion: true,
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ledger_head", x => x.id);
                    table.CheckConstraint("ck_ledger_head_seq", "[seq] >= 0");
                    table.CheckConstraint("ck_ledger_head_single_row", "[id] = 1");
                }
            );

            migrationBuilder.CreateTable(
                name: "handovers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    item_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    from_person = table.Column<string>(
                        type: "nvarchar(128)",
                        maxLength: 128,
                        nullable: false,
                        collation: "Latin1_General_100_BIN2"
                    ),
                    to_kind = table.Column<string>(
                        type: "varchar(8)",
                        unicode: false,
                        maxLength: 8,
                        nullable: false
                    ),
                    to_id = table.Column<string>(
                        type: "nvarchar(128)",
                        maxLength: 128,
                        nullable: false,
                        collation: "Latin1_General_100_BIN2"
                    ),
                    status = table.Column<string>(
                        type: "varchar(16)",
                        unicode: false,
                        maxLength: 16,
                        nullable: false
                    ),
                    requested_at = table.Column<DateTime>(type: "datetime2(6)", nullable: false),
                    expires_at = table.Column<DateTime>(type: "datetime2(6)", nullable: false),
                    resolved_at = table.Column<DateTime>(type: "datetime2(6)", nullable: true),
                    resolved_by = table.Column<string>(
                        type: "nvarchar(128)",
                        maxLength: 128,
                        nullable: true,
                        collation: "Latin1_General_100_BIN2"
                    ),
                    request_seq = table.Column<long>(type: "bigint", nullable: false),
                    resolution_seq = table.Column<long>(type: "bigint", nullable: true),
                    row_version = table.Column<byte[]>(
                        type: "rowversion",
                        rowVersion: true,
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_handovers", x => x.id);
                    table.CheckConstraint("ck_handovers_expiry", "[expires_at] > [requested_at]");
                    table.CheckConstraint(
                        "ck_handovers_not_to_self",
                        "NOT ([to_kind] = 'person' AND [to_id] = [from_person])"
                    );
                    table.CheckConstraint(
                        "ck_handovers_resolution",
                        "([status] = 'pending' AND [resolved_at] IS NULL AND [resolved_by] IS NULL AND [resolution_seq] IS NULL) OR ([status] <> 'pending' AND [resolved_at] IS NOT NULL AND [resolved_by] IS NOT NULL AND [resolution_seq] IS NOT NULL)"
                    );
                    table.CheckConstraint(
                        "ck_handovers_seq",
                        "[request_seq] >= 1 AND ([resolution_seq] IS NULL OR [resolution_seq] > [request_seq])"
                    );
                    table.CheckConstraint(
                        "ck_handovers_status",
                        "[status] IN ('pending', 'accepted', 'declined', 'expired')"
                    );
                    table.CheckConstraint(
                        "ck_handovers_to_kind",
                        "[to_kind] IN ('person', 'unit')"
                    );
                    table.ForeignKey(
                        name: "fk_handovers_items",
                        column: x => x.item_id,
                        principalTable: "items",
                        principalColumn: "id"
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "expiry_outbox",
                columns: table => new
                {
                    handover_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    due_at = table.Column<DateTime>(type: "datetime2(6)", nullable: false),
                    dispatched_at = table.Column<DateTime>(type: "datetime2(6)", nullable: true),
                    attempts = table.Column<int>(type: "int", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_expiry_outbox", x => x.handover_id);
                    table.CheckConstraint("ck_expiry_outbox_attempts", "[attempts] >= 0");
                    table.ForeignKey(
                        name: "fk_expiry_outbox_handovers",
                        column: x => x.handover_id,
                        principalTable: "handovers",
                        principalColumn: "id"
                    );
                }
            );

            migrationBuilder.InsertData(
                table: "ledger_head",
                columns: new[] { "id", "entry_hash", "seq" },
                values: new object[]
                {
                    (byte)1,
                    new byte[]
                    {
                        29,
                        83,
                        3,
                        254,
                        70,
                        150,
                        212,
                        235,
                        189,
                        4,
                        180,
                        119,
                        195,
                        204,
                        58,
                        75,
                        191,
                        170,
                        176,
                        172,
                        174,
                        36,
                        111,
                        71,
                        14,
                        246,
                        229,
                        154,
                        33,
                        4,
                        168,
                        241,
                    },
                    0L,
                }
            );

            migrationBuilder.CreateIndex(
                name: "ix_expiry_outbox_due",
                table: "expiry_outbox",
                column: "due_at",
                filter: "[dispatched_at] IS NULL"
            );

            migrationBuilder.CreateIndex(
                name: "ix_handovers_item_id",
                table: "handovers",
                column: "item_id"
            );

            migrationBuilder.CreateIndex(
                name: "ux_handovers_item_pending",
                table: "handovers",
                column: "item_id",
                unique: true,
                filter: "[status] = 'pending'"
            );

            migrationBuilder.CreateIndex(
                name: "ix_ledger_item_id",
                table: "ledger",
                column: "item_id"
            );

            migrationBuilder.CreateIndex(
                name: "ux_ledger_entry_hash",
                table: "ledger",
                column: "entry_hash",
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "ux_ledger_prev_hash",
                table: "ledger",
                column: "prev_hash",
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "expiry_outbox");

            migrationBuilder.DropTable(name: "ledger");

            migrationBuilder.DropTable(name: "ledger_head");

            migrationBuilder.DropTable(name: "handovers");

            migrationBuilder.DropTable(name: "items");
        }
    }
}
