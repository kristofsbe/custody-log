using System.Globalization;
using CustodyLog.Core.Handovers;

namespace CustodyLog.Core.Ledger;

/// <summary>
/// Payload builders with the exact v1 key set of each kind (docs/ledger-encoding.md section 3), and drafts
/// that pair each payload with its kind.
/// </summary>
public static class Payloads
{
    /// <summary>The fixed actor of <see cref="EntryKind.HandoverExpired"/>.</summary>
    public const string ExpiryActor = "system:expiry";

    /// <summary><c>ItemRegistered</c>: <c>caseRef</c>, <c>description</c>.</summary>
    public static Payload ItemRegistered(string caseRef, string description) =>
        Payload.Of(("caseRef", caseRef), ("description", description));

    /// <summary><c>HandoverRequested</c>: <c>expiresAt</c>, <c>handoverId</c>, <c>toId</c>, <c>toKind</c>.</summary>
    public static Payload HandoverRequested(Guid handoverId, HandoverTarget to, Timestamp expiresAt)
    {
        ArgumentNullException.ThrowIfNull(to);
        return Payload.Of(
            ("expiresAt", expiresAt.ToString()),
            ("handoverId", Id(handoverId)),
            ("toId", to.Id),
            ("toKind", to.Kind.WireName())
        );
    }

    /// <summary>
    /// <c>HandoverAccepted</c>: <c>handoverId</c>, <c>unit</c> (the unit id for a request to a unit, the empty
    /// string for a request to a person).
    /// </summary>
    public static Payload HandoverAccepted(Guid handoverId, string unit) =>
        Payload.Of(("handoverId", Id(handoverId)), ("unit", unit));

    /// <summary><c>HandoverDeclined</c>: <c>handoverId</c>.</summary>
    public static Payload HandoverDeclined(Guid handoverId) =>
        Payload.Of(("handoverId", Id(handoverId)));

    /// <summary><c>HandoverExpired</c>: <c>handoverId</c>.</summary>
    public static Payload HandoverExpired(Guid handoverId) =>
        Payload.Of(("handoverId", Id(handoverId)));

    /// <summary>Lowercase canonical UUID text, the form used in payloads and the encoding.</summary>
    public static string Id(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);
}
