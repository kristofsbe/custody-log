using CustodyLog.Adapters.Sql.Rows;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql.Outbox;

/// <summary>An outbox row that has not been dispatched yet.</summary>
/// <param name="HandoverId">The handover (and the message id).</param>
/// <param name="DueAt">The handover's <c>expiresAt</c> (UTC, database clock).</param>
/// <param name="Attempts">Failed dispatch attempts so far.</param>
public sealed record PendingExpiry(Guid HandoverId, DateTimeOffset DueAt, int Attempts);

/// <summary>A pending handover whose expiry message was dispatched but never expired it.</summary>
/// <param name="HandoverId">The handover.</param>
/// <param name="ExpiresAt">Its <c>expiresAt</c> (UTC, database clock).</param>
/// <param name="RecoveryAttempts">Recovery messages sent so far.</param>
public sealed record OverdueExpiry(Guid HandoverId, DateTimeOffset ExpiresAt, int RecoveryAttempts);

/// <summary>
/// Reads and marks the expiry outbox for the dispatcher and the recovery pass. Rows are written by the request
/// transaction; this class only reads them and sets <c>dispatched_at</c>, <c>attempts</c>, <c>recovery_attempts</c>
/// and <c>next_recovery_at</c> (the app role has no DELETE).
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

    /// <summary>
    /// Up to <paramref name="max"/> handovers that are still pending more than <paramref name="grace"/> after
    /// <c>expiresAt</c> although their expiry message was dispatched (lost or dead-lettered), and whose recovery
    /// backoff is over; earliest <c>expiresAt</c> first. Undispatched rows are left to the dispatcher. Database
    /// clock.
    /// </summary>
    public async Task<IReadOnlyList<OverdueExpiry>> ReadOverdueAsync(
        TimeSpan grace,
        int max,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(grace, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        var now = (await DbClock.NowAsync(db, cancellationToken)).ToUtcDateTime();
        var cutoff = now - grace;
        var rows = await db
            .ExpiryOutbox.AsNoTracking()
            .Where(o =>
                o.DispatchedAt != null && (o.NextRecoveryAt == null || o.NextRecoveryAt <= now)
            )
            .Join(
                db.Handovers.AsNoTracking()
                    .Where(h => h.Status == HandoverStatus.Pending && h.ExpiresAt < cutoff),
                o => o.HandoverId,
                h => h.Id,
                (o, h) =>
                    new
                    {
                        h.Id,
                        h.ExpiresAt,
                        o.RecoveryAttempts,
                    }
            )
            .OrderBy(r => r.ExpiresAt)
            .Take(max)
            .ToListAsync(cancellationToken);
        return rows.Select(r => new OverdueExpiry(
                r.Id,
                new DateTimeOffset(DateTime.SpecifyKind(r.ExpiresAt, DateTimeKind.Utc)),
                r.RecoveryAttempts
            ))
            .ToList();
    }

    /// <summary>
    /// Records recovery attempt <paramref name="attempt"/> and leaves the row alone for
    /// <paramref name="backoff"/> (database clock). Returns false when the row is not at attempt
    /// <paramref name="attempt"/> - 1 any more (another worker recorded it first; its message has the same id
    /// and the queue drops the second one).
    /// </summary>
    public async Task<bool> RecordRecoveryAsync(
        Guid handoverId,
        int attempt,
        TimeSpan backoff,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        ArgumentOutOfRangeException.ThrowIfLessThan(backoff, TimeSpan.Zero);
        var next = (await DbClock.NowAsync(db, cancellationToken)).ToUtcDateTime() + backoff;
        var updated = await db
            .ExpiryOutbox.Where(o =>
                o.HandoverId == handoverId && o.RecoveryAttempts == attempt - 1
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(o => o.RecoveryAttempts, attempt)
                        .SetProperty(o => o.NextRecoveryAt, next),
                cancellationToken
            );
        return updated == 1;
    }
}
