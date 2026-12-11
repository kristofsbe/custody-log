using System.Collections.Immutable;

namespace CustodyLog.Adapters.Sql.Rows;

/// <summary>One ledger entry as stored (table <c>ledger</c>). Append-only: never updated or deleted.</summary>
public sealed class LedgerRow
{
    public long Seq { get; set; }
    public byte FormatVersion { get; set; }
    public required string Kind { get; set; }
    public Guid ItemId { get; set; }
    public required string Actor { get; set; }
    public DateTime OccurredAt { get; set; }

    /// <summary>Payload in canonical JSON form (docs/ledger-encoding.md section 6).</summary>
    public required string PayloadJson { get; set; }

    public ImmutableArray<byte> PrevHash { get; set; }
    public ImmutableArray<byte> EntryHash { get; set; }
}
