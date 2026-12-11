using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql.Outbox;

/// <summary>An outbox row that has not been dispatched yet.</summary>
/// <param name="HandoverId">The handover (and the message id).</param>
/// <param name="DueAt">The handover's <c>expiresAt</c> (UTC, database clock).</param>
/// <param name="Attempts">Failed dispatch attempts so far.</param>
public sealed record PendingExpiry(Guid HandoverId, DateTimeOffset DueAt, int Attempts);

/// <summary>
/// Reads and marks the expiry outbox for the dispatcher. Rows are written by the request transaction; this
/// class only reads them and sets <c>dispatched_at</c> / <c>attempts</c> (the app role has no DELETE).
/// </summary>
public sealed class ExpiryOutboxStore(CustodyDbContext db)
{
    /// <summary>Up to <paramref name="max"/> undispatched rows, earliest due first.</summary>
    public async Task<IReadOnlyList<PendingExpiry>> ReadUndispatchedAsync(
        int max,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        var rows = await db
            .ExpiryOutbox.AsNoTracking()
            .Where(o => o.DispatchedAt == null)
            .OrderBy(o => o.DueAt)
            .Take(max)
            .Select(o => new
            {
                o.HandoverId,
                o.DueAt,
                o.Attempts,
            })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new PendingExpiry(
                r.HandoverId,
                new DateTimeOffset(DateTime.SpecifyKind(r.DueAt, DateTimeKind.Utc)),
                r.Attempts
            ))
            .ToList();
    }

    /// <summary>
    /// Marks a row dispatched (database clock). Returns false when another dispatcher marked it first; the
    /// message it scheduled is a duplicate that the queue drops.
    /// </summary>
    public async Task<bool> MarkDispatchedAsync(
        Guid handoverId,
        CancellationToken cancellationToken
    )
    {
        var now = (await DbClock.NowAsync(db, cancellationToken)).ToUtcDateTime();
        var updated = await db
            .ExpiryOutbox.Where(o => o.HandoverId == handoverId && o.DispatchedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.DispatchedAt, now), cancellationToken);
        return updated == 1;
    }

    /// <summary>Counts a failed dispatch attempt; the row stays undispatched and is tried again.</summary>
    public async Task RecordFailedAttemptAsync(
        Guid handoverId,
        CancellationToken cancellationToken
    ) =>
        await db
            .ExpiryOutbox.Where(o => o.HandoverId == handoverId && o.DispatchedAt == null)
            .ExecuteUpdateAsync(
                s => s.SetProperty(o => o.Attempts, o => o.Attempts + 1),
                cancellationToken
            );
}
