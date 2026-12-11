using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Provisioning;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Testing;

/// <summary>
/// One test database on the <see cref="DatabaseFixture"/> server, with connection strings for the three
/// principals: sa (owner, can do anything), the app login and the verifier login.
/// </summary>
public sealed class CustodyDatabase
{
    private readonly Func<string, string, string, string> _connectionStringFor;

    internal CustodyDatabase(
        string name,
        string adminConnectionString,
        DatabaseLogin appLogin,
        DatabaseLogin verifierLogin,
        Func<string, string, string, string> connectionStringFor
    )
    {
        Name = name;
        AdminConnectionString = adminConnectionString;
        AppLogin = appLogin;
        VerifierLogin = verifierLogin;
        _connectionStringFor = connectionStringFor;
    }

    public string Name { get; }

    /// <summary>sa: the "admin with full database access" of the threat model.</summary>
    public string AdminConnectionString { get; }

    public DatabaseLogin AppLogin { get; }

    public DatabaseLogin VerifierLogin { get; }

    /// <summary>The app login: member of the app role only.</summary>
    public string AppConnectionString =>
        _connectionStringFor(Name, AppLogin.Name, AppLogin.Password);

    /// <summary>The verifier login: SELECT on the ledger only.</summary>
    public string VerifierConnectionString =>
        _connectionStringFor(Name, VerifierLogin.Name, VerifierLogin.Password);

    public CustodyDbContext CreateAdminContext() => CreateContext(AdminConnectionString);

    public CustodyDbContext CreateAppContext() => CreateContext(AppConnectionString);

    public CustodyDbContext CreateVerifierContext() => CreateContext(VerifierConnectionString);

    /// <summary>An EF Core context over the given connection string.</summary>
    public static CustodyDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<CustodyDbContext>().UseSqlServer(connectionString).Options);

    /// <summary>Runs one statement over its own connection and returns the number of affected rows.</summary>
    public static async Task<int> ExecuteAsync(
        string connectionString,
        string sql,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(sql);
        await using var context = CreateContext(connectionString);
        return await context.Database.ExecuteSqlRawAsync(NoPlaceholders(sql), cancellationToken);
    }

    /// <summary>Runs one query over its own connection; the single column must be named <c>Value</c>.</summary>
    public static async Task<T> ScalarAsync<T>(
        string connectionString,
        string sql,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(sql);
        await using var context = CreateContext(connectionString);
        return await context
            .Database.SqlQueryRaw<T>(NoPlaceholders(sql))
            .SingleAsync(cancellationToken);
    }

    // EF Core reads {0}-style parameter placeholders in raw SQL; these statements take no parameters,
    // so literal braces (for example JSON '{}') are escaped.
    private static string NoPlaceholders(string sql) =>
        sql.Replace("{", "{{", StringComparison.Ordinal)
            .Replace("}", "}}", StringComparison.Ordinal);
}
