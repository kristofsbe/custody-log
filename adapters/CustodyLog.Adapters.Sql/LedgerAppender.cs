using System.Collections.Immutable;
using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Core;
using CustodyLog.Core.Ledger;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql;

/// <summary>Seq and entry hash of the last ledger entry (seq 0 and GENESIS for an empty ledger).</summary>
public readonly record struct LedgerHead(long Seq, ImmutableArray<byte> EntryHash);

/// <summary>The head row, locked by <see cref="LedgerAppender.LockHeadAsync"/> until the transaction ends.</summary>
public sealed class LockedHead
{
    internal LockedHead(LedgerHeadRow row) => Row = row;

    internal LedgerHeadRow Row { get; }

    /// <summary>The current head as core sees it.</summary>
    public ChainHead Head => new((ulong)Row.Seq, Hash32.FromBytes(Row.EntryHash.AsSpan()));
}

/// <summary>
/// Appends to the ledger. The head row is the serialization point: <see cref="LockHeadAsync"/> locks it
/// with UPDLOCK, HOLDLOCK, so a second appender waits until the first transaction ends and then sees the
/// new head. The caller saves and commits the entry together with its other changes in one transaction.
/// Ledger rows are only ever added (lint rule 003-ledger-append-only).
/// </summary>
public static class LedgerAppender
{
    private const int HashLength = 32;

    /// <summary>Locks the head row for the rest of the transaction. Requires an open transaction.</summary>
    public static async Task<LockedHead> LockHeadAsync(
        CustodyDbContext db,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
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
        return new LockedHead(head);
    }

    /// <summary>
    /// Builds the next entry from <paramref name="draft"/> with core's <see cref="ChainAppender"/> (seq, prevHash
    /// and entry hash all come from core), adds it and moves the head. Nothing is written until SaveChanges.
    /// </summary>
    /// <exception cref="InvalidOperationException">The codec rejects the draft (a writer bug).</exception>
    public static LedgerRow Stage(CustodyDbContext db, LockedHead head, EntryDraft draft)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(draft);
        var entry = ChainAppender.Append(head.Head, draft) switch
        {
            CodecOk<LedgerEntry> ok => ok.Value,
            CodecFailed<LedgerEntry> failed => throw new InvalidOperationException(
                $"The ledger codec rejected the entry: {failed.Error}"
            ),
            _ => throw new InvalidOperationException("Unknown codec result."),
        };
        return Stage(db, head, ToRow(entry));
    }

    /// <summary>The stored form of <paramref name="entry"/> (docs/ledger-encoding.md section 7).</summary>
    public static LedgerRow ToRow(LedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new LedgerRow
        {
            Seq = checked((long)entry.Seq),
            FormatVersion = checked((byte)entry.FormatVersion),
            Kind = entry.Kind.WireName(),
            ItemId = entry.ItemId,
            Actor = entry.Actor,
            OccurredAt = entry.OccurredAt.ToUtcDateTime(),
            PayloadJson = CanonicalPayloadJson.Write(entry.Payload),
            PrevHash = [.. entry.PrevHash.ToArray()],
            EntryHash = [.. entry.EntryHash.ToArray()],
        };
    }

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
        ArgumentNullException.ThrowIfNull(build);
        var head = await LockHeadAsync(db, cancellationToken);
        return Stage(db, head, build(new LedgerHead(head.Row.Seq, head.Row.EntryHash)));
    }

    private static LedgerRow Stage(CustodyDbContext db, LockedHead locked, LedgerRow row)
    {
        ArgumentNullException.ThrowIfNull(db);
        var head = locked.Row;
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
