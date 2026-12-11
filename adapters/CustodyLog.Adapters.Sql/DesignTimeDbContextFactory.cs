using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CustodyLog.Adapters.Sql;

/// <summary>
/// Used by <c>dotnet ef migrations add</c> only. Creating a migration never connects, so the connection
/// string names no server and carries no credentials.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<CustodyDbContext>
{
    public CustodyDbContext CreateDbContext(string[] args) =>
        new(
            new DbContextOptionsBuilder<CustodyDbContext>()
                .UseSqlServer("Server=design-time-only;Database=custody")
                .Options
        );
}
