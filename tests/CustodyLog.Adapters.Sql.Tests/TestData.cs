using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Rows;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

[assembly: AssemblyFixture(typeof(CustodyLog.Testing.DatabaseFixture))]

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>Synthetic rows. Hashes are stand-ins (the real encoder lives in core/); the database only sees 32 bytes.</summary>
internal static class TestData
{
    public static readonly DateTime At = new(2026, 3, 14, 10, 42, 0, DateTimeKind.Utc);

    public static ImmutableArray<byte> FakeHash(long seq, ImmutableArray<byte> prevHash)
    {
        Span<byte> input = stackalloc byte[40];
        BinaryPrimitives.WriteInt64BigEndian(input, seq);
        prevHash.AsSpan().CopyTo(input[8..]);
        return [.. SHA256.HashData(input)];
    }

    public static LedgerRow Entry(LedgerHead head, Guid itemId, string actor = "officer-ana") =>
        new()
        {
            Seq = head.Seq + 1,
            FormatVersion = 1,
            Kind = "ItemRegistered",
            ItemId = itemId,
            Actor = actor,
            OccurredAt = At,
            PayloadJson =
                """{"caseRef":"CASE-2026-0042","description":"Laptop, grey, serial SYN-0001"}""",
            PrevHash = head.EntryHash,
            EntryHash = FakeHash(head.Seq + 1, head.EntryHash),
        };

    public static ItemRow Item(Guid id, long sinceSeq, string holder = "officer-ana") =>
        new()
        {
            Id = id,
            Description = "Laptop, grey, serial SYN-0001",
            CaseRef = "CASE-2026-0042",
            Holder = holder,
            HolderSinceSeq = sinceSeq,
            RegisteredAt = At,
        };

    public static HandoverRow PendingHandover(
        Guid itemId,
        long requestSeq,
        string from = "officer-ana"
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            ItemId = itemId,
            FromPerson = from,
            ToKind = HandoverTargetKind.Unit,
            ToId = "evidence-room",
            Status = HandoverStatus.Pending,
            RequestedAt = At,
            ExpiresAt = At.AddDays(1),
            RequestSeq = requestSeq,
        };

    /// <summary>Appends one entry in its own transaction and returns it.</summary>
    public static async Task<LedgerRow> AppendAsync(
        CustodyDbContext db,
        Guid itemId,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var row = await LedgerAppender.StageAppendAsync(
            db,
            head => Entry(head, itemId),
            cancellationToken
        );
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return row;
    }

    /// <summary>Registers an item: ledger entry and item row in one transaction.</summary>
    public static async Task<ItemRow> RegisterItemAsync(
        CustodyDbContext db,
        CancellationToken cancellationToken,
        string holder = "officer-ana"
    )
    {
        var itemId = Guid.NewGuid();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var entry = await LedgerAppender.StageAppendAsync(
            db,
            head => Entry(head, itemId, holder),
            cancellationToken
        );
        var item = Item(itemId, entry.Seq, holder);
        db.Items.Add(item);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return item;
    }

    /// <summary>The SQL error number behind an exception (directly or as the inner exception of an EF Core error).</summary>
    public static int SqlErrorNumber(Exception exception) =>
        exception switch
        {
            SqlException sql => sql.Number,
            DbUpdateException { InnerException: SqlException sql } => sql.Number,
            _ => throw new InvalidOperationException("Not a SQL error.", exception),
        };
}

/// <summary>SQL Server error numbers asserted by the tests.</summary>
internal static class SqlErrors
{
    /// <summary>The permission was denied on the object.</summary>
    public const int PermissionDenied = 229;

    /// <summary>Cannot find the object because it does not exist or you do not have permissions.</summary>
    public const int ObjectNotFoundOrNoPermission = 1088;

    /// <summary>Violation of a PRIMARY KEY or UNIQUE constraint.</summary>
    public const int UniqueConstraint = 2627;

    /// <summary>Cannot insert duplicate key row (unique index).</summary>
    public const int UniqueIndex = 2601;

    /// <summary>A CHECK or FOREIGN KEY constraint was violated.</summary>
    public const int ConstraintConflict = 547;

    /// <summary>Login failed.</summary>
    public const int LoginFailed = 18456;
}
