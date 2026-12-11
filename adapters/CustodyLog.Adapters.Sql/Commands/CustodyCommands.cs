using System.Data;
using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Core;
using CustodyLog.Core.Handovers;
using CustodyLog.Core.Ledger;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using CoreStatus = CustodyLog.Core.Handovers.HandoverStatus;
using CoreTargetKind = CustodyLog.Core.Handovers.HandoverTargetKind;
using RowStatus = CustodyLog.Adapters.Sql.Rows.HandoverStatus;
using RowTargetKind = CustodyLog.Adapters.Sql.Rows.HandoverTargetKind;

namespace CustodyLog.Adapters.Sql.Commands;

/// <summary>Result of <see cref="CustodyCommands.RegisterItemAsync"/>.</summary>
public sealed record RegisterResult(ItemRow Item, LedgerRow Entry);

/// <summary>Result of a handover request: <see cref="Decision"/> is null when the item does not exist.</summary>
/// <param name="Decision">Core's decision.</param>
/// <param name="Handover">The stored request when granted.</param>
public sealed record RequestResult(RequestDecision? Decision, HandoverRow? Handover);

/// <summary>Result of an accept or decline: <see cref="Decision"/> is null when the handover does not exist.</summary>
/// <param name="Decision">Core's decision.</param>
/// <param name="Handover">The stored request after the decision (resolved when granted).</param>
public sealed record ResolveResult(ResolveDecision? Decision, HandoverRow? Handover);

/// <summary>Result of the expiry handler: <see cref="Decision"/> is null when the handover does not exist.</summary>
/// <param name="Decision">Core's decision.</param>
/// <param name="Handover">The stored request after the decision.</param>
public sealed record ExpireResult(ExpireDecision? Decision, HandoverRow? Handover);

/// <summary>
/// The application transactions. Each runs in one database transaction, takes the time from the database
/// clock inside it, lets core decide (<see cref="HandoverRules"/>) and build the entry
/// (<see cref="ChainAppender"/>), and appends exactly one ledger entry through the head-row serialization
/// point when the decision is granted. No message broker is called inside a transaction: a request writes an
/// expiry outbox row and a dispatcher schedules the message after commit.
/// </summary>
/// <remarks>
/// Resolutions read the handover before the head lock and are guarded by its <c>rowversion</c>; a request is
/// guarded by the filtered unique index (one pending request per item). A lost race
/// (<see cref="DbUpdateConcurrencyException"/> or a unique violation) rolls back and runs the transaction again,
/// where core sees the committed state and answers <c>already-resolved</c> or <c>active-request-exists</c>.
/// </remarks>
public sealed class CustodyCommands(CustodyDbContext db)
{
    private const int MaxAttempts = 3;
    private const int UniqueIndexError = 2601;
    private const int UniqueConstraintError = 2627;

    /// <summary>Registers an item with <paramref name="actor"/> as first holder and appends <c>ItemRegistered</c>.</summary>
    public Task<RegisterResult> RegisterItemAsync(
        string actor,
        string caseRef,
        string description,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(caseRef);
        ArgumentNullException.ThrowIfNull(description);
        var itemId = Guid.NewGuid();
        return InTransactionAsync(
            async ct =>
            {
                var head = await LedgerAppender.LockHeadAsync(db, ct);
                var now = await DbClock.NowAsync(db, ct);
                var entry = LedgerAppender.Stage(
                    db,
                    head,
                    new EntryDraft(
                        EntryKind.ItemRegistered,
                        itemId,
                        actor,
                        now,
                        Payloads.ItemRegistered(caseRef, description)
                    )
                );
                var item = new ItemRow
                {
                    Id = itemId,
                    Description = description,
                    CaseRef = caseRef,
                    Holder = actor,
                    HolderSinceSeq = entry.Seq,
                    RegisteredAt = entry.OccurredAt,
                };
                db.Items.Add(item);
                return (true, new RegisterResult(item, entry));
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Requests a handover: request row, <c>HandoverRequested</c> entry and expiry outbox row in one transaction.
    /// Check order: validation, not-found, not-holder, active-request-exists.
    /// </summary>
    public Task<RequestResult> RequestHandoverAsync(
        string actor,
        Guid itemId,
        HandoverTarget to,
        int? expiresInSeconds,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(to);
        var handoverId = Guid.NewGuid();
        return InTransactionAsync(
            async ct =>
            {
                // Lock first: item and pending request are read in the serialized section, so the holder and
                // the pending request are consistent with each other.
                var head = await LedgerAppender.LockHeadAsync(db, ct);
                var now = await DbClock.NowAsync(db, ct);
                var item = await db
                    .Items.AsNoTracking()
                    .SingleOrDefaultAsync(i => i.Id == itemId, ct);
                if (item is null)
                {
                    // Validation comes before not-found: ask core about an item nobody holds and keep only a
                    // validation error.
                    var unknown = HandoverRules.Request(
                        actor,
                        new ItemCustody(itemId, "", null),
                        to,
                        expiresInSeconds,
                        now,
                        handoverId
                    );
                    return (false, new RequestResult(unknown as RequestInvalid, null));
                }

                var active = await PendingHandoverIdAsync(itemId, ct);
                var decision = HandoverRules.Request(
                    actor,
                    new ItemCustody(item.Id, item.Holder, active),
                    to,
                    expiresInSeconds,
                    now,
                    handoverId
                );
                if (decision is not RequestGranted granted)
                {
                    return (false, new RequestResult(decision, null));
                }

                var entry = LedgerAppender.Stage(db, head, granted.Entry);
                var row = ToNewRow(granted.Handover, entry.Seq);
                db.Handovers.Add(row);
                db.ExpiryOutbox.Add(
                    new ExpiryOutboxRow { HandoverId = row.Id, DueAt = row.ExpiresAt }
                );
                return (true, new RequestResult(decision, row));
            },
            cancellationToken
        );
    }

    /// <summary>Accepts: resolves the request, makes the caller the holder and appends <c>HandoverAccepted</c>.</summary>
    public Task<ResolveResult> AcceptHandoverAsync(
        Caller caller,
        Guid handoverId,
        CancellationToken cancellationToken = default
    ) => ResolveAsync(caller, handoverId, HandoverRules.Accept, cancellationToken);

    /// <summary>Declines: resolves the request and appends <c>HandoverDeclined</c>; custody stays with the sender.</summary>
    public Task<ResolveResult> DeclineHandoverAsync(
        Caller caller,
        Guid handoverId,
        CancellationToken cancellationToken = default
    ) => ResolveAsync(caller, handoverId, HandoverRules.Decline, cancellationToken);

    /// <summary>
    /// The expiry handler: appends <c>HandoverExpired</c> (actor <c>system:expiry</c>) when the request is still
    /// pending at or after <c>expiresAt</c> by the database clock. Idempotent: a resolved request, a duplicate or
    /// an early message changes nothing.
    /// </summary>
    public Task<ExpireResult> ExpireHandoverAsync(
        Guid handoverId,
        CancellationToken cancellationToken = default
    ) =>
        InTransactionAsync(
            async ct =>
            {
                var row = await db
                    .Handovers.AsTracking()
                    .SingleOrDefaultAsync(h => h.Id == handoverId, ct);
                if (row is null)
                {
                    return (false, new ExpireResult(null, null));
                }

                var head = await LedgerAppender.LockHeadAsync(db, ct);
                var now = await DbClock.NowAsync(db, ct);
                var decision = HandoverRules.Expire(ToState(row), now);
                if (decision is not ExpireGranted granted)
                {
                    return (false, new ExpireResult(decision, row));
                }

                var entry = LedgerAppender.Stage(db, head, granted.Entry);
                ApplyResolution(row, granted.Handover, entry.Seq);
                return (true, new ExpireResult(decision, row));
            },
            cancellationToken
        );

    private Task<ResolveResult> ResolveAsync(
        Caller caller,
        Guid handoverId,
        Func<HandoverState, Caller, Timestamp, ResolveDecision> rule,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(caller);
        return InTransactionAsync(
            async ct =>
            {
                // Read before the head lock: the rowversion guards the decision made on this read.
                var row = await db
                    .Handovers.AsTracking()
                    .SingleOrDefaultAsync(h => h.Id == handoverId, ct);
                if (row is null)
                {
                    return (false, new ResolveResult(null, null));
                }

                var head = await LedgerAppender.LockHeadAsync(db, ct);
                var now = await DbClock.NowAsync(db, ct);
                var decision = rule(ToState(row), caller, now);
                if (decision is not ResolveGranted granted)
                {
                    return (false, new ResolveResult(decision, row));
                }

                var entry = LedgerAppender.Stage(db, head, granted.Entry);
                ApplyResolution(row, granted.Handover, entry.Seq);
                if (granted.Handover.Status == CoreStatus.Accepted)
                {
                    var item = await db.Items.AsTracking().SingleAsync(i => i.Id == row.ItemId, ct);
                    item.Holder = caller.PersonId;
                    item.HolderSinceSeq = entry.Seq;
                }

                return (true, new ResolveResult(decision, row));
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Runs <paramref name="body"/> in a read-committed transaction. Commits when it returns <c>true</c> (after
    /// SaveChanges), rolls back otherwise. A lost race rolls back and runs the body again on fresh state.
    /// </summary>
    private async Task<T> InTransactionAsync<T>(
        Func<CancellationToken, Task<(bool Commit, T Result)>> body,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            try
            {
                var (commit, result) = await body(cancellationToken);
                if (!commit)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return result;
                }

                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (DbUpdateException error) when (attempt < MaxAttempts && IsLostRace(error))
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }
    }

    private static bool IsLostRace(DbUpdateException error) =>
        error is DbUpdateConcurrencyException
        || error.InnerException
            is SqlException { Number: UniqueIndexError or UniqueConstraintError };

    private Task<Guid?> PendingHandoverIdAsync(Guid itemId, CancellationToken ct) =>
        db
            .Handovers.Where(h => h.ItemId == itemId && h.Status == RowStatus.Pending)
            .Select(h => (Guid?)h.Id)
            .SingleOrDefaultAsync(ct);

    /// <summary>The stored request as core sees it.</summary>
    public static HandoverState ToState(HandoverRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var to = new HandoverTarget(
            row.ToKind == RowTargetKind.Unit ? CoreTargetKind.Unit : CoreTargetKind.Person,
            row.ToId
        );
        var requestedAt = Timestamp.FromUtcDateTime(row.RequestedAt);
        var expiresAt = Timestamp.FromUtcDateTime(row.ExpiresAt);
        return row.Status == RowStatus.Pending
            ? HandoverState.Pending(row.Id, row.ItemId, row.FromPerson, to, requestedAt, expiresAt)
            : HandoverState.Resolved(
                row.Id,
                row.ItemId,
                row.FromPerson,
                to,
                requestedAt,
                expiresAt,
                ToCore(row.Status),
                Timestamp.FromUtcDateTime(
                    row.ResolvedAt ?? throw new InvalidOperationException("Resolved without time.")
                ),
                row.ResolvedBy ?? throw new InvalidOperationException("Resolved without actor.")
            );
    }

    private static HandoverRow ToNewRow(HandoverState state, long requestSeq) =>
        new()
        {
            Id = state.Id,
            ItemId = state.ItemId,
            FromPerson = state.From,
            ToKind =
                state.To.Kind == CoreTargetKind.Unit ? RowTargetKind.Unit : RowTargetKind.Person,
            ToId = state.To.Id,
            Status = RowStatus.Pending,
            RequestedAt = state.RequestedAt.ToUtcDateTime(),
            ExpiresAt = state.ExpiresAt.ToUtcDateTime(),
            RequestSeq = requestSeq,
        };

    private static void ApplyResolution(HandoverRow row, HandoverState state, long resolutionSeq)
    {
        row.Status = ToRow(state.Status);
        row.ResolvedAt = state.ResolvedAt?.ToUtcDateTime();
        row.ResolvedBy = state.ResolvedBy;
        row.ResolutionSeq = resolutionSeq;
    }

    private static CoreStatus ToCore(RowStatus status) =>
        status switch
        {
            RowStatus.Pending => CoreStatus.Pending,
            RowStatus.Accepted => CoreStatus.Accepted,
            RowStatus.Declined => CoreStatus.Declined,
            RowStatus.Expired => CoreStatus.Expired,
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };

    private static RowStatus ToRow(CoreStatus status) =>
        status switch
        {
            CoreStatus.Pending => RowStatus.Pending,
            CoreStatus.Accepted => RowStatus.Accepted,
            CoreStatus.Declined => RowStatus.Declined,
            CoreStatus.Expired => RowStatus.Expired,
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };
}
