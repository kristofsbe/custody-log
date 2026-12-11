namespace CustodyLog.Core.Handovers;

/// <summary>Lifecycle of a handover request. Only <see cref="Pending"/> can change.</summary>
public enum HandoverStatus
{
    /// <summary>Waiting for the receiver; blocks a new request for the item.</summary>
    Pending = 0,

    /// <summary>The receiver accepted; the caller became the holder.</summary>
    Accepted = 1,

    /// <summary>The receiver declined; the sender keeps the item.</summary>
    Declined = 2,

    /// <summary>Not resolved before <c>expiresAt</c>; the sender keeps the item.</summary>
    Expired = 3,
}

/// <summary>A handover request and how it ended.</summary>
public sealed record HandoverState
{
    private HandoverState(
        Guid id,
        Guid itemId,
        string from,
        HandoverTarget to,
        Timestamp requestedAt,
        Timestamp expiresAt,
        HandoverStatus status,
        Timestamp? resolvedAt,
        string? resolvedBy
    )
    {
        Id = id;
        ItemId = itemId;
        From = from;
        To = to;
        RequestedAt = requestedAt;
        ExpiresAt = expiresAt;
        Status = status;
        ResolvedAt = resolvedAt;
        ResolvedBy = resolvedBy;
    }

    /// <summary>Handover id.</summary>
    public Guid Id { get; }

    /// <summary>The evidence item.</summary>
    public Guid ItemId { get; }

    /// <summary>The sender: the holder when the request was made.</summary>
    public string From { get; }

    /// <summary>The receiver.</summary>
    public HandoverTarget To { get; }

    /// <summary>Database time of the request.</summary>
    public Timestamp RequestedAt { get; }

    /// <summary>From this instant on the request can no longer be accepted or declined.</summary>
    public Timestamp ExpiresAt { get; }

    /// <summary>Current status.</summary>
    public HandoverStatus Status { get; }

    /// <summary>When it was accepted, declined or expired; null while pending.</summary>
    public Timestamp? ResolvedAt { get; }

    /// <summary>Who resolved it (a person id, or <c>system:expiry</c>); null while pending.</summary>
    public string? ResolvedBy { get; }

    /// <summary>A pending request, as stored or as just created.</summary>
    public static HandoverState Pending(
        Guid id,
        Guid itemId,
        string from,
        HandoverTarget to,
        Timestamp requestedAt,
        Timestamp expiresAt
    )
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        return new(
            id,
            itemId,
            from,
            to,
            requestedAt,
            expiresAt,
            HandoverStatus.Pending,
            null,
            null
        );
    }

    /// <summary>A resolved request, as stored.</summary>
    /// <exception cref="ArgumentException"><paramref name="status"/> is <see cref="HandoverStatus.Pending"/>.</exception>
    public static HandoverState Resolved(
        Guid id,
        Guid itemId,
        string from,
        HandoverTarget to,
        Timestamp requestedAt,
        Timestamp expiresAt,
        HandoverStatus status,
        Timestamp resolvedAt,
        string resolvedBy
    )
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(resolvedBy);
        if (status == HandoverStatus.Pending)
        {
            throw new ArgumentException("A resolved request is not pending.", nameof(status));
        }

        return new(id, itemId, from, to, requestedAt, expiresAt, status, resolvedAt, resolvedBy);
    }

    internal HandoverState Resolve(HandoverStatus status, Timestamp at, string by) =>
        new(Id, ItemId, From, To, RequestedAt, ExpiresAt, status, at, by);
}

/// <summary>Custody of an item as the request rule needs it.</summary>
/// <param name="ItemId">The item.</param>
/// <param name="Holder">Current holder (person id).</param>
/// <param name="ActiveHandoverId">The pending request, if any.</param>
public sealed record ItemCustody(Guid ItemId, string Holder, Guid? ActiveHandoverId);

/// <summary>The authenticated caller: the token subject and its unit claims.</summary>
/// <param name="PersonId">The <c>sub</c> claim.</param>
/// <param name="Units">The <c>unit</c> claims. Compared ordinally whatever comparer the collection uses.</param>
public sealed record Caller(string PersonId, IReadOnlyCollection<string> Units)
{
    /// <summary>A caller with no unit claims.</summary>
    public static Caller Person(string personId) => new(personId, []);
}
