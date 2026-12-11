using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Provisioning;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;
using Xunit;

namespace CustodyLog.Testing;

/// <summary>
/// One database server container per test assembly (register with
/// <c>[assembly: AssemblyFixture(typeof(DatabaseFixture))]</c>). It sits on its own Docker network
/// under <see cref="NetworkAlias"/> so <see cref="BrokerFixture"/> can use it as its backing store.
/// Host ports are random; the container and network are removed on dispose.
/// Each test creates its own database with <see cref="CreateDatabaseAsync"/>, so tests never share state.
/// </summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    /// <summary>Host name of the database container on <see cref="Network"/>.</summary>
    public const string NetworkAlias = "database";

    private readonly MsSqlContainer _container;

    public DatabaseFixture()
    {
        SaPassword = Secrets.NewPassword();
        var network = new NetworkBuilder().WithName($"custody-test-{Secrets.NewSuffix()}");
        var container = new MsSqlBuilder(ContainerImages.Database);
        if (ContainerLog.Logger is { } logger)
        {
            network = network.WithLogger(logger);
            container = container.WithLogger(logger);
        }

        Network = network.Build();
        _container = container
            .WithPassword(SaPassword)
            .WithNetwork(Network)
            .WithNetworkAliases(NetworkAlias)
            .Build();
    }

    /// <summary>The Docker network the database container is attached to.</summary>
    public INetwork Network { get; }

    /// <summary>The sa password (random per run). Never print it.</summary>
    public string SaPassword { get; }

    /// <summary>The database container, for fixtures that reuse it (<see cref="BrokerFixture"/>).</summary>
    public MsSqlContainer Container => _container;

    /// <summary>sa connection to <c>master</c>.</summary>
    public string MasterConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await Network.CreateAsync();
        await _container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await _container.DisposeAsync();
        await Network.DisposeAsync();
    }

    /// <summary>
    /// Creates a new database, applies all migrations and provisions an app and a verifier login with
    /// random passwords.
    /// </summary>
    public async Task<CustodyDatabase> CreateDatabaseAsync(
        CancellationToken cancellationToken = default
    )
    {
        var database = await CreateEmptyDatabaseAsync(cancellationToken);
        await using (var context = database.CreateAdminContext())
        {
            await context.Database.MigrateAsync(cancellationToken);
        }

        await LoginProvisioner.ProvisionAsync(
            database.AdminConnectionString,
            database.AppLogin,
            database.VerifierLogin,
            cancellationToken
        );
        return database;
    }

    /// <summary>Creates a new, empty database (no migrations, no logins).</summary>
    public async Task<CustodyDatabase> CreateEmptyDatabaseAsync(
        CancellationToken cancellationToken = default
    )
    {
        var suffix = Secrets.NewSuffix();
        var name = $"custody_{suffix}";
        await using (var connection = new SqlConnection(MasterConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                "DECLARE @sql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@name); EXEC sys.sp_executesql @sql;",
                connection
            );
            command.Parameters.AddWithValue("@name", name);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return new CustodyDatabase(
            name,
            ConnectionStringFor(name, "sa", SaPassword),
            new DatabaseLogin($"app_{suffix}", Secrets.NewPassword()),
            new DatabaseLogin($"verifier_{suffix}", Secrets.NewPassword()),
            ConnectionStringFor
        );
    }

    private string ConnectionStringFor(string database, string user, string password) =>
        new SqlConnectionStringBuilder(MasterConnectionString)
        {
            InitialCatalog = database,
            UserID = user,
            Password = password,
        }.ConnectionString;
}
