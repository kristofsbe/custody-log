using System.Collections.Immutable;
using CustodyLog.Adapters.Sql.Rows;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql;

/// <summary>Seq and entry hash of the last ledger entry (seq 0 and GENESIS for an empty ledger).</summary>
public readonly record struct LedgerHead(long Seq, ImmutableArray<byte> EntryHash);

/// <summary>
/// Appends to the ledger. The head row is the serialization point: <see cref="StageAppendAsync"/> locks it
/// with UPDLOCK, HOLDLOCK, so a second appender waits until the first transaction ends and then sees the
/// new head. The caller saves and commits the entry together with its other changes in one transaction.
/// </summary>
public static class LedgerAppender
{
    private const int HashLength = 32;

    /// <summary>
    /// Locks the head, asks <paramref name="build"/> for the next entry (seq = head.Seq + 1,
    /// prevHash = head.EntryHash), adds it and moves the head. Requires an open transaction;
    /// nothing is written until the caller calls SaveChanges and commits.
    /// </summary>
    public static async Task<LedgerRow> StageAppendAsync(
        CustodyDbContext db,
        Func<LedgerHead, LedgerRow> build,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(build);
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Appending to the ledger requires an open transaction: the head lock is held until commit."
            );
        }

        var head = await db
            .LedgerHead.FromSql(
                $"SELECT * FROM [ledger_head] WITH (UPDLOCK, HOLDLOCK) WHERE [id] = {LedgerHeadRow.SingletonId}"
            )
            .AsTracking()
            .SingleAsync(cancellationToken);

        var row = build(new LedgerHead(head.Seq, head.EntryHash));
        if (row.Seq != head.Seq + 1)
        {
            throw new InvalidOperationException($"Next seq must be {head.Seq + 1}, got {row.Seq}.");
        }

        if (!row.PrevHash.AsSpan().SequenceEqual(head.EntryHash.AsSpan()))
        {
            throw new InvalidOperationException("prevHash must equal the entry hash of the head.");
        }

        // binary(32) pads shorter values with zeros; reject them here instead.
        if (row.EntryHash.Length != HashLength)
        {
            throw new InvalidOperationException($"entryHash must be {HashLength} bytes.");
        }

        db.Ledger.Add(row);
        head.Seq = row.Seq;
        head.EntryHash = row.EntryHash;
        return row;
    }
}
