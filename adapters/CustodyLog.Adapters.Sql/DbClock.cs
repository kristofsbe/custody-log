using CustodyLog.Core;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Sql;

/// <summary>
/// The database clock. Every time a rule depends on (<c>requestedAt</c>, <c>expiresAt</c>, overdue accepts,
/// expiry) comes from <c>SYSUTCDATETIME()</c> read inside the transaction, so API hosts with skewed clocks
/// still agree on what is overdue.
/// </summary>
public static class DbClock
{
    /// <summary><c>SYSUTCDATETIME()</c>, truncated to whole microseconds (the ledger precision).</summary>
    public static async Task<Timestamp> NowAsync(
        CustodyDbContext db,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var now = await db
            .Database.SqlQueryRaw<DateTime>("SELECT SYSUTCDATETIME() AS [Value]")
            .SingleAsync(cancellationToken);
        return Timestamp.FromUtcDateTime(now);
    }
}
