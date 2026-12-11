using CustodyLog.Adapters.Sql.Queries;
using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Core;
using CustodyLog.Core.Handovers;
using CustodyLog.Core.Ledger;
using CoreStatus = CustodyLog.Core.Handovers.HandoverStatus;
using CoreTargetKind = CustodyLog.Core.Handovers.HandoverTargetKind;
using RowStatus = CustodyLog.Adapters.Sql.Rows.HandoverStatus;
using RowTargetKind = CustodyLog.Adapters.Sql.Rows.HandoverTargetKind;

namespace CustodyLog.Api;

// Wire shapes of contracts/openapi.yaml. Timestamps are canonical text (six fractional digits, Z), hashes
// lowercase hex, ids lowercase UUIDs.

internal sealed record RegisterItemRequest(string Description, string CaseRef);

internal sealed record RequestHandoverRequest(HandoverTargetDto To, int? ExpiresInSeconds);

internal sealed record HandoverTargetDto(string Kind, string Id);

internal sealed record HolderDto(string PersonId, long SinceSeq, string Since);

internal sealed record HandoverSummaryDto(
    Guid Id,
    HandoverTargetDto To,
    string RequestedAt,
    string ExpiresAt
);

internal sealed record ItemDto(
    Guid Id,
    string Description,
    string CaseRef,
    HolderDto Holder,
    HandoverSummaryDto? ActiveHandover,
    string RegisteredAt
);

internal sealed record HandoverDto(
    Guid Id,
    Guid ItemId,
    string From,
    HandoverTargetDto To,
    string Status,
    string RequestedAt,
    string ExpiresAt,
    string? ResolvedAt,
    string? ResolvedBy,
    long RequestSeq,
    long? ResolutionSeq
);

internal sealed record CustodyPeriodDto(
    string Holder,
    string From,
    string? To,
    long FromSeq,
    long? ToSeq
);

internal sealed record LedgerEntryDto(
    long Seq,
    int FormatVersion,
    string Kind,
    Guid ItemId,
    string Actor,
    string OccurredAt,
    IReadOnlyDictionary<string, string> Payload,
    string PrevHash,
    string EntryHash
);

internal sealed record ItemHistoryDto(
    Guid ItemId,
    IReadOnlyList<CustodyPeriodDto> Periods,
    IReadOnlyList<LedgerEntryDto> Entries
);

internal sealed record LedgerPageDto(IReadOnlyList<LedgerEntryDto> Entries, long? NextAfterSeq);

internal sealed record LedgerHeadDto(long Seq, string EntryHash);

/// <summary>Rows to wire shapes.</summary>
internal static class Wire
{
    public static string Time(DateTime value) => Timestamp.FromUtcDateTime(value).ToString();

    public static string Status(CoreStatus status) =>
        status switch
        {
            CoreStatus.Pending => "pending",
            CoreStatus.Accepted => "accepted",
            CoreStatus.Declined => "declined",
            CoreStatus.Expired => "expired",
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };

    public static string Status(RowStatus status) =>
        status switch
        {
            RowStatus.Pending => "pending",
            RowStatus.Accepted => "accepted",
            RowStatus.Declined => "declined",
            RowStatus.Expired => "expired",
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };

    public static HandoverTargetDto Target(HandoverRow row) =>
        new(
            row.ToKind == RowTargetKind.Unit
                ? CoreTargetKind.Unit.WireName()
                : CoreTargetKind.Person.WireName(),
            row.ToId
        );

    public static ItemDto Item(ItemView view)
    {
        var (item, holderEntry, active) = view;
        return new ItemDto(
            item.Id,
            item.Description,
            item.CaseRef,
            new HolderDto(item.Holder, item.HolderSinceSeq, Time(holderEntry.OccurredAt)),
            active is null
                ? null
                : new HandoverSummaryDto(
                    active.Id,
                    Target(active),
                    Time(active.RequestedAt),
                    Time(active.ExpiresAt)
                ),
            Time(item.RegisteredAt)
        );
    }

    public static HandoverDto Handover(HandoverRow row) =>
        new(
            row.Id,
            row.ItemId,
            row.FromPerson,
            Target(row),
            Status(row.Status),
            Time(row.RequestedAt),
            Time(row.ExpiresAt),
            row.ResolvedAt is { } resolvedAt ? Time(resolvedAt) : null,
            row.ResolvedBy,
            row.RequestSeq,
            row.ResolutionSeq
        );

    public static LedgerEntryDto Entry(LedgerRow row)
    {
        var payload = new Dictionary<string, string>(StringComparer.Ordinal);
        if (CanonicalPayloadJson.TryParse(row.PayloadJson, out var parsed))
        {
            foreach (var (key, value) in parsed.Pairs)
            {
                payload[key] = value;
            }
        }

        return new LedgerEntryDto(
            row.Seq,
            row.FormatVersion,
            row.Kind,
            row.ItemId,
            row.Actor,
            Time(row.OccurredAt),
            payload,
            Convert.ToHexStringLower(row.PrevHash.AsSpan()),
            Convert.ToHexStringLower(row.EntryHash.AsSpan())
        );
    }

    /// <summary>
    /// Custody periods: each <c>ItemRegistered</c> or <c>HandoverAccepted</c> entry starts a period held by its
    /// actor and ends the previous one.
    /// </summary>
    public static ItemHistoryDto History(ItemHistoryView view)
    {
        var periods = new List<CustodyPeriodDto>();
        foreach (var entry in view.Entries)
        {
            if (
                !EntryKinds.TryParse(entry.Kind, out var kind)
                || kind is not (EntryKind.ItemRegistered or EntryKind.HandoverAccepted)
            )
            {
                continue;
            }

            var from = Time(entry.OccurredAt);
            if (periods.Count > 0)
            {
                periods[^1] = periods[^1] with { To = from, ToSeq = entry.Seq };
            }

            periods.Add(new CustodyPeriodDto(entry.Actor, from, null, entry.Seq, null));
        }

        return new ItemHistoryDto(view.Item.Id, periods, [.. view.Entries.Select(Entry)]);
    }
}
