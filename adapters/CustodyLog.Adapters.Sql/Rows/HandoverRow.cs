using System.ComponentModel.DataAnnotations;

namespace CustodyLog.Adapters.Sql.Rows;

/// <summary>A handover request (table <c>handovers</c>). At most one pending request per item.</summary>
public sealed class HandoverRow
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public required string FromPerson { get; set; }
    public HandoverTargetKind ToKind { get; set; }
    public required string ToId { get; set; }
    public HandoverStatus Status { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public long RequestSeq { get; set; }
    public long? ResolutionSeq { get; set; }

    /// <summary>Optimistic concurrency token: two resolutions of one request cannot both commit.</summary>
    [Timestamp]
    public ulong RowVersion { get; set; }
}
