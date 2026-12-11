using System.Data;
using CustodyLog.Adapters.Sql.Rows;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql.Queries;

/// <summary>An item with the entry that made the current holder the holder and its pending request.</summary>
public sealed record ItemView(ItemRow Item, LedgerRow HolderEntry, HandoverRow? ActiveHandover);

/// <summary>An item and all its ledger entries in seq order.</summary>
public sealed record ItemHistoryView(ItemRow Item, IReadOnlyList<LedgerRow> Entries);

/// <summary>A page of the global ledger; <see cref="HasMore"/> when more entries existed at read time.</summary>
public sealed record LedgerPageView(IReadOnlyList<LedgerRow> Entries, bool HasMore);

/// <summary>
/// Read side of the API. Reads that combine several tables run in one <c>SNAPSHOT</c> transaction, so they
/// see one committed state and never wait for an open append.
/// </summary>
public sealed class CustodyQueries(CustodyDbContext db)
{
    /// <summary>The item, or null when it does not exist.</summary>
    public Task<ItemView?> GetItemAsync(
        Guid itemId,
        CancellationToken cancellationToken = default
    ) =>
        InSnapshotAsync(
            async ct =>
            {
                var item = await db.Items.SingleOrDefaultAsync(i => i.Id == itemId, ct);
                if (item is null)
                {
                    return null;
                }

                var holderEntry = await db.Ledger.SingleAsync(
                    e => e.Seq == item.HolderSinceSeq,
                    ct
                );
                var active = await db
                    .Handovers.Where(h => h.ItemId == itemId && h.Status == HandoverStatus.Pending)
                    .SingleOrDefaultAsync(ct);
                return new ItemView(item, holderEntry, active);
            },
            cancellationToken
        );

    /// <summary>The handover, or null when it does not exist.</summary>
    public Task<HandoverRow?> GetHandoverAsync(
        Guid handoverId,
        CancellationToken cancellationToken = default
    ) => db.Handovers.SingleOrDefaultAsync(h => h.Id == handoverId, cancellationToken);

    /// <summary>The item and its entries, or null when the item does not exist.</summary>
    public Task<ItemHistoryView?> GetItemHistoryAsync(
        Guid itemId,
        CancellationToken cancellationToken = default
    ) =>
        InSnapshotAsync(
            async ct =>
            {
                var item = await db.Items.SingleOrDefaultAsync(i => i.Id == itemId, ct);
                if (item is null)
                {
                    return null;
                }

                var entries = await db
                    .Ledger.Where(e => e.ItemId == itemId)
                    .OrderBy(e => e.Seq)
                    .ToListAsync(ct);
                return new ItemHistoryView(item, entries);
            },
            cancellationToken
        );

    /// <summary>Entries with <c>seq &gt; afterSeq</c> in ascending order, at most <paramref name="limit"/>.</summary>
    public async Task<LedgerPageView> GetLedgerPageAsync(
        long afterSeq,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSeq);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var rows = await db
            .Ledger.Where(e => e.Seq > afterSeq)
            .OrderBy(e => e.Seq)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        return new LedgerPageView(rows, hasMore);
    }

    /// <summary>All entries in seq order, read in one <c>SNAPSHOT</c> transaction.</summary>
    public Task<IReadOnlyList<LedgerRow>> GetLedgerAsync(
        CancellationToken cancellationToken = default
    ) =>
        InSnapshotAsync<IReadOnlyList<LedgerRow>>(
            async ct => await db.Ledger.OrderBy(e => e.Seq).ToListAsync(ct),
            cancellationToken
        );

    /// <summary>The head row (seq 0 and GENESIS for an empty ledger).</summary>
    public Task<LedgerHeadRow> GetHeadAsync(CancellationToken cancellationToken = default) =>
        db.LedgerHead.SingleAsync(cancellationToken);

    private async Task<T> InSnapshotAsync<T>(
        Func<CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.Snapshot,
            cancellationToken
        );
        var result = await body(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
