using System.ComponentModel.DataAnnotations;

namespace CustodyLog.Adapters.Sql.Rows;

/// <summary>An evidence item and its current holder (table <c>items</c>).</summary>
public sealed class ItemRow
{
    public Guid Id { get; set; }
    public required string Description { get; set; }
    public required string CaseRef { get; set; }

    /// <summary>Person id of the current holder.</summary>
    public required string Holder { get; set; }

    /// <summary>Ledger seq of the entry that made <see cref="Holder"/> the holder.</summary>
    public long HolderSinceSeq { get; set; }

    public DateTime RegisteredAt { get; set; }

    [Timestamp]
    public ulong RowVersion { get; set; }
}
