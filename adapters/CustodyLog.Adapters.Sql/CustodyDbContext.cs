using System.Collections.Immutable;
using System.Text;
using CustodyLog.Adapters.Sql.Rows;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql;

/// <summary>
/// EF Core model of the custody database. Table and column names are snake_case; every timestamp is
/// <c>datetime2(6)</c> in UTC (microseconds, as in the ledger encoding).
/// </summary>
public sealed class CustodyDbContext(DbContextOptions<CustodyDbContext> options)
    : DbContext(options)
{
    public DbSet<LedgerRow> Ledger => Set<LedgerRow>();
    public DbSet<LedgerHeadRow> LedgerHead => Set<LedgerHeadRow>();
    public DbSet<ItemRow> Items => Set<ItemRow>();
    public DbSet<HandoverRow> Handovers => Set<HandoverRow>();
    public DbSet<ExpiryOutboxRow> ExpiryOutbox => Set<ExpiryOutboxRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder
            .Properties<DateTime>()
            .HaveColumnType("datetime2(6)")
            .HaveConversion<UtcDateTimeConverter>();
        configurationBuilder
            .Properties<ImmutableArray<byte>>()
            .HaveColumnType("binary(32)")
            .HaveConversion<ImmutableBytesConverter, ImmutableBytesComparer>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ConfigureLedger(modelBuilder);
        ConfigureLedgerHead(modelBuilder);
        ConfigureItems(modelBuilder);
        ConfigureHandovers(modelBuilder);
        ConfigureExpiryOutbox(modelBuilder);

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(SnakeCase(property.Name));
            }
        }
    }

    private static void ConfigureLedger(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<LedgerRow>(e =>
        {
            e.ToTable(CustodySchema.Ledger, t =>
            {
                // EF must not use OUTPUT without INTO on a table with triggers.
                t.HasTrigger(CustodySchema.LedgerAppendOnlyTrigger);
                t.HasCheckConstraint("ck_ledger_seq", "[seq] >= 1");
                t.HasCheckConstraint("ck_ledger_format_version", "[format_version] >= 1");
                t.HasCheckConstraint(
                    "ck_ledger_kind_length",
                    "DATALENGTH([kind]) BETWEEN 1 AND 64"
                );
                t.HasCheckConstraint("ck_ledger_actor_length", "LEN([actor]) >= 1");
                t.HasCheckConstraint(
                    "ck_ledger_payload_json",
                    "ISJSON([payload_json], OBJECT) = 1"
                );
            });
            e.HasKey(x => x.Seq).HasName("pk_ledger");
            e.Property(x => x.Seq).ValueGeneratedNever();
            e.Property(x => x.Kind)
                .HasMaxLength(64)
                .IsUnicode(false)
                .UseCollation(CustodySchema.IdentityCollation);
            e.Property(x => x.Actor)
                .HasMaxLength(128)
                .UseCollation(CustodySchema.IdentityCollation);
            e.Property(x => x.PayloadJson).HasColumnType("nvarchar(max)");
            e.HasIndex(x => x.PrevHash).IsUnique().HasDatabaseName("ux_ledger_prev_hash");
            e.HasIndex(x => x.EntryHash).IsUnique().HasDatabaseName("ux_ledger_entry_hash");
            e.HasIndex(x => x.ItemId).HasDatabaseName("ix_ledger_item_id");
        });

    private static void ConfigureLedgerHead(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<LedgerHeadRow>(e =>
        {
            e.ToTable(CustodySchema.LedgerHead, t =>
            {
                t.HasCheckConstraint("ck_ledger_head_single_row", "[id] = 1");
                t.HasCheckConstraint("ck_ledger_head_seq", "[seq] >= 0");
            });
            e.HasKey(x => x.Id).HasName("pk_ledger_head");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.RowVersion).IsRowVersion().HasConversion<byte[]>();
            // Empty ledger: seq 0, entry hash = GENESIS (docs/ledger-encoding.md section 4).
            e.HasData(
                new LedgerHeadRow
                {
                    Id = LedgerHeadRow.SingletonId,
                    Seq = 0,
                    EntryHash = [.. CustodySchema.GenesisHash],
                }
            );
        });

    private static void ConfigureItems(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<ItemRow>(e =>
        {
            e.ToTable(CustodySchema.Items, t =>
            {
                t.HasCheckConstraint("ck_items_description_length", "LEN([description]) >= 1");
                t.HasCheckConstraint("ck_items_case_ref_length", "LEN([case_ref]) >= 1");
                t.HasCheckConstraint("ck_items_holder_length", "LEN([holder]) >= 1");
                t.HasCheckConstraint("ck_items_holder_since_seq", "[holder_since_seq] >= 1");
            });
            e.HasKey(x => x.Id).HasName("pk_items");
            e.Property(x => x.Id).ValueGeneratedNever();
            // The API limits descriptions to 200 code points, up to 400 UTF-16 code units.
            e.Property(x => x.Description).HasMaxLength(400);
            e.Property(x => x.CaseRef).HasMaxLength(50).IsUnicode(false);
            e.Property(x => x.Holder)
                .HasMaxLength(128)
                .UseCollation(CustodySchema.IdentityCollation);
            e.Property(x => x.RowVersion).IsRowVersion().HasConversion<byte[]>();
        });

    private static void ConfigureHandovers(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<HandoverRow>(e =>
        {
            e.ToTable(CustodySchema.Handovers, t =>
            {
                t.HasCheckConstraint(
                    "ck_handovers_status",
                    "[status] IN ('pending', 'accepted', 'declined', 'expired')"
                );
                t.HasCheckConstraint("ck_handovers_to_kind", "[to_kind] IN ('person', 'unit')");
                t.HasCheckConstraint(
                    "ck_handovers_resolution",
                    "([status] = 'pending' AND [resolved_at] IS NULL AND [resolved_by] IS NULL AND [resolution_seq] IS NULL)"
                        + " OR ([status] <> 'pending' AND [resolved_at] IS NOT NULL AND [resolved_by] IS NOT NULL AND [resolution_seq] IS NOT NULL)"
                );
                t.HasCheckConstraint("ck_handovers_expiry", "[expires_at] > [requested_at]");
                t.HasCheckConstraint(
                    "ck_handovers_seq",
                    "[request_seq] >= 1 AND ([resolution_seq] IS NULL OR [resolution_seq] > [request_seq])"
                );
                t.HasCheckConstraint(
                    "ck_handovers_not_to_self",
                    "NOT ([to_kind] = 'person' AND [to_id] = [from_person])"
                );
            });
            e.HasKey(x => x.Id).HasName("pk_handovers");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.FromPerson)
                .HasMaxLength(128)
                .UseCollation(CustodySchema.IdentityCollation);
            e.Property(x => x.ToKind)
                .HasMaxLength(8)
                .IsUnicode(false)
                .HasConversion(v => EnumText.ToText(v), v => EnumText.ToTargetKind(v));
            e.Property(x => x.ToId).HasMaxLength(128).UseCollation(CustodySchema.IdentityCollation);
            e.Property(x => x.Status)
                .HasMaxLength(16)
                .IsUnicode(false)
                .HasConversion(v => EnumText.ToText(v), v => EnumText.ToStatus(v));
            e.Property(x => x.ResolvedBy)
                .HasMaxLength(128)
                .UseCollation(CustodySchema.IdentityCollation);
            e.Property(x => x.RowVersion).IsRowVersion().HasConversion<byte[]>();
            e.HasOne<ItemRow>()
                .WithMany()
                .HasForeignKey(x => x.ItemId)
                .HasConstraintName("fk_handovers_items")
                .OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => x.ItemId, "ix_handovers_item_id");
            e.HasIndex(x => x.ItemId, CustodySchema.OnePendingHandoverPerItemIndex)
                .IsUnique()
                .HasFilter("[status] = 'pending'")
                .HasDatabaseName(CustodySchema.OnePendingHandoverPerItemIndex);
        });

    private static void ConfigureExpiryOutbox(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<ExpiryOutboxRow>(e =>
        {
            e.ToTable(CustodySchema.ExpiryOutbox, t =>
            {
                t.HasCheckConstraint("ck_expiry_outbox_attempts", "[attempts] >= 0");
                t.HasCheckConstraint(
                    "ck_expiry_outbox_recovery_attempts",
                    "[recovery_attempts] >= 0"
                );
            });
            e.HasKey(x => x.HandoverId).HasName("pk_expiry_outbox");
            e.Property(x => x.HandoverId).ValueGeneratedNever();
            e.HasOne<HandoverRow>()
                .WithOne()
                .HasForeignKey<ExpiryOutboxRow>(x => x.HandoverId)
                .HasConstraintName("fk_expiry_outbox_handovers")
                .OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => x.DueAt)
                .HasFilter("[dispatched_at] IS NULL")
                .HasDatabaseName("ix_expiry_outbox_due");
        });

    private static string SnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }
}
