using CustodyLog.Core.Ledger;

namespace CustodyLog.Core.Handovers;

/// <summary>Outcome of a handover request.</summary>
public abstract record RequestDecision
{
    private protected RequestDecision() { }
}

/// <summary>The request is made: store <see cref="Handover"/> and append <see cref="Entry"/> in one transaction.</summary>
public sealed record RequestGranted(HandoverState Handover, EntryDraft Entry) : RequestDecision;

/// <summary><c>validation</c> (400): <see cref="Field"/> is invalid.</summary>
public sealed record RequestInvalid(string Field, string Message) : RequestDecision;

/// <summary><c>not-holder</c> (403): only the current holder may request a handover.</summary>
public sealed record RequestNotHolder : RequestDecision;

/// <summary><c>active-request-exists</c> (409): the item already has a pending request.</summary>
public sealed record RequestActiveExists(Guid ActiveHandoverId) : RequestDecision;

/// <summary>Outcome of an accept or decline.</summary>
public abstract record ResolveDecision
{
    private protected ResolveDecision() { }
}

/// <summary>
/// Accepted or declined: store <see cref="Handover"/> (and, for an accept, the caller as holder) and append
/// <see cref="Entry"/> in one transaction guarded by the request's concurrency token.
/// </summary>
public sealed record ResolveGranted(HandoverState Handover, EntryDraft Entry) : ResolveDecision;

/// <summary><c>not-eligible</c> (403): not the target person, not in the target unit, or the sender.</summary>
public sealed record ResolveNotEligible : ResolveDecision;

/// <summary><c>already-resolved</c> (409): the request is no longer pending.</summary>
public sealed record ResolveAlreadyResolved(HandoverStatus Resolution) : ResolveDecision;

/// <summary><c>request-overdue</c> (409): still pending, but the database clock is at or after <c>expiresAt</c>.</summary>
public sealed record ResolveOverdue(Timestamp ExpiresAt) : ResolveDecision;

/// <summary>Outcome of the expiry handler.</summary>
public abstract record ExpireDecision
{
    private protected ExpireDecision() { }
}

/// <summary>Expire it: store <see cref="Handover"/> and append <see cref="Entry"/>; custody stays with the sender.</summary>
public sealed record ExpireGranted(HandoverState Handover, EntryDraft Entry) : ExpireDecision;

/// <summary>Nothing to do: already accepted, declined or expired. Makes the handler idempotent.</summary>
public sealed record ExpireAlreadyResolved(HandoverStatus Resolution) : ExpireDecision;

/// <summary>Nothing to do yet: the clock is before <c>expiresAt</c> (a message delivered early).</summary>
public sealed record ExpireNotDue(Timestamp ExpiresAt) : ExpireDecision;

/// <summary>
/// Handover decisions. Pure: the database clock and current state are passed in; the caller applies the
/// decision in one transaction. Identities (person ids, unit ids) are compared ordinally and case-sensitively.
/// </summary>
public static class HandoverRules
{
    /// <summary>Lower bound of <c>expiresInSeconds</c>.</summary>
    public const int MinExpiresInSeconds = 30;

    /// <summary>Upper bound of <c>expiresInSeconds</c> (7 days).</summary>
    public const int MaxExpiresInSeconds = 604_800;

    /// <summary>Default of <c>expiresInSeconds</c> (24 hours).</summary>
    public const int DefaultExpiresInSeconds = 86_400;

    /// <summary>
    /// Request a handover. Checks in this order: validation (target id pattern, not to oneself,
    /// <c>expiresInSeconds</c> in 30..604800), <c>not-holder</c>, <c>active-request-exists</c>. A pending
    /// request blocks a new one also after its <c>expiresAt</c>, until the expiry handler resolves it.
    /// </summary>
    public static RequestDecision Request(
        string actor,
        ItemCustody item,
        HandoverTarget to,
        int? expiresInSeconds,
        Timestamp dbNow,
        Guid newHandoverId
    )
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(to);

        if (!HandoverTargetKinds.IsValidId(to.Id))
        {
            return new RequestInvalid("to.id", "Must match ^[A-Za-z0-9][A-Za-z0-9._@-]{0,127}$.");
        }

        if (to.Kind == HandoverTargetKind.Person && SameId(to.Id, actor))
        {
            return new RequestInvalid("to", "A handover to oneself is not allowed.");
        }

        var seconds = expiresInSeconds ?? DefaultExpiresInSeconds;
        if (
            seconds is < MinExpiresInSeconds or > MaxExpiresInSeconds
            || !dbNow.TryAddSeconds(seconds, out var expiresAt)
        )
        {
            return new RequestInvalid("expiresInSeconds", "Must be between 30 and 604800.");
        }

        if (!SameId(item.Holder, actor))
        {
            return new RequestNotHolder();
        }

        if (item.ActiveHandoverId is { } active)
        {
            return new RequestActiveExists(active);
        }

        var handover = HandoverState.Pending(
            newHandoverId,
            item.ItemId,
            actor,
            to,
            dbNow,
            expiresAt
        );
        var entry = new EntryDraft(
            EntryKind.HandoverRequested,
            item.ItemId,
            actor,
            dbNow,
            Payloads.HandoverRequested(newHandoverId, to, expiresAt)
        );
        return new RequestGranted(handover, entry);
    }

    /// <summary>
    /// True when <paramref name="caller"/> may accept or decline: the target person, or a member of the target
    /// unit, and never the sender.
    /// </summary>
    public static bool IsEligible(HandoverState handover, Caller caller)
    {
        ArgumentNullException.ThrowIfNull(handover);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(caller.Units);
        if (SameId(caller.PersonId, handover.From))
        {
            return false;
        }

        return handover.To.Kind switch
        {
            HandoverTargetKind.Person => SameId(caller.PersonId, handover.To.Id),
            HandoverTargetKind.Unit => caller.Units.Any(unit => SameId(unit, handover.To.Id)),
            _ => throw new ArgumentOutOfRangeException(
                nameof(handover),
                handover.To.Kind,
                "Unknown target kind."
            ),
        };
    }

    /// <summary>
    /// Accept. Checks in this order: <c>not-eligible</c>, <c>already-resolved</c>, <c>request-overdue</c>
    /// (<paramref name="dbNow"/> at or after <c>expiresAt</c>).
    /// </summary>
    public static ResolveDecision Accept(HandoverState handover, Caller caller, Timestamp dbNow)
    {
        ArgumentNullException.ThrowIfNull(handover);
        ArgumentNullException.ThrowIfNull(caller);
        return Resolve(handover, caller, dbNow, HandoverStatus.Accepted);
    }

    /// <summary>Decline. Same eligibility, check order and conflicts as <see cref="Accept"/>.</summary>
    public static ResolveDecision Decline(HandoverState handover, Caller caller, Timestamp dbNow)
    {
        ArgumentNullException.ThrowIfNull(handover);
        ArgumentNullException.ThrowIfNull(caller);
        return Resolve(handover, caller, dbNow, HandoverStatus.Declined);
    }

    /// <summary>
    /// Expiry handler: a pending request at or after <c>expiresAt</c> expires; anything else is a no-op, so a
    /// repeated or late message changes nothing.
    /// </summary>
    public static ExpireDecision Expire(HandoverState handover, Timestamp dbNow)
    {
        ArgumentNullException.ThrowIfNull(handover);
        if (handover.Status != HandoverStatus.Pending)
        {
            return new ExpireAlreadyResolved(handover.Status);
        }

        if (dbNow < handover.ExpiresAt)
        {
            return new ExpireNotDue(handover.ExpiresAt);
        }

        var entry = new EntryDraft(
            EntryKind.HandoverExpired,
            handover.ItemId,
            Payloads.ExpiryActor,
            dbNow,
            Payloads.HandoverExpired(handover.Id)
        );
        return new ExpireGranted(
            handover.Resolve(HandoverStatus.Expired, dbNow, Payloads.ExpiryActor),
            entry
        );
    }

    private static ResolveDecision Resolve(
        HandoverState handover,
        Caller caller,
        Timestamp dbNow,
        HandoverStatus outcome
    )
    {
        if (!IsEligible(handover, caller))
        {
            return new ResolveNotEligible();
        }

        if (handover.Status != HandoverStatus.Pending)
        {
            return new ResolveAlreadyResolved(handover.Status);
        }

        if (dbNow >= handover.ExpiresAt)
        {
            return new ResolveOverdue(handover.ExpiresAt);
        }

        var entry = outcome switch
        {
            HandoverStatus.Accepted => new EntryDraft(
                EntryKind.HandoverAccepted,
                handover.ItemId,
                caller.PersonId,
                dbNow,
                Payloads.HandoverAccepted(
                    handover.Id,
                    handover.To.Kind == HandoverTargetKind.Unit ? handover.To.Id : ""
                )
            ),
            HandoverStatus.Declined => new EntryDraft(
                EntryKind.HandoverDeclined,
                handover.ItemId,
                caller.PersonId,
                dbNow,
                Payloads.HandoverDeclined(handover.Id)
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(outcome),
                outcome,
                "Not a resolution."
            ),
        };
        return new ResolveGranted(handover.Resolve(outcome, dbNow, caller.PersonId), entry);
    }

    private static bool SameId(string? left, string? right) =>
        string.Equals(left, right, StringComparison.Ordinal);
}
