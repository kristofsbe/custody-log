using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;

namespace CustodyLog.Adapters.Sql.Rows;

/// <summary>
/// The single row of <c>ledger_head</c> (id 1): seq and entry hash of the last entry.
/// Every append locks this row first, so appends are serialized and the chain cannot fork.
/// </summary>
public sealed class LedgerHeadRow
{
    public const byte SingletonId = 1;

    public byte Id { get; set; }
    public long Seq { get; set; }
    public ImmutableArray<byte> EntryHash { get; set; }

    [Timestamp]
    public ulong RowVersion { get; set; }
}
