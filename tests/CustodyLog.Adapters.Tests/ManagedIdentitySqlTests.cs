using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Provisioning;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Adapters.Tests;

/// <summary>Managed-identity connection strings and the contained-user script; nothing connects.</summary>
public sealed class ManagedIdentitySqlTests
{
    private const string ManagedIdentityConnection =
        "Server=tcp:custody-demo.database.windows.net,1433;Database=custody;Authentication=Active Directory Managed Identity;User Id=00000000-0000-0000-0000-000000000001;Encrypt=True";

    [Theory]
    [InlineData(ManagedIdentityConnection, SqlAuthenticationMethod.ActiveDirectoryManagedIdentity)]
    [InlineData(
        "Server=tcp:custody-demo.database.windows.net,1433;Encrypt=True;Authentication=\"Active Directory Default\";Database=custody",
        SqlAuthenticationMethod.ActiveDirectoryDefault
    )]
    public void TheDbContextAcceptsADirectoryConnectionString(
        string connection,
        SqlAuthenticationMethod expected
    )
    {
        Assert.Equal(expected, new SqlConnectionStringBuilder(connection).Authentication);
        using var db = new CustodyDbContext(
            new DbContextOptionsBuilder<CustodyDbContext>().UseSqlServer(connection).Options
        );
        var used = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
        Assert.Equal(expected, used.Authentication);
        Assert.Equal("custody", used.InitialCatalog);
        Assert.Empty(used.Password);
    }

    [Fact]
    public void TheScriptCreatesContainedUsersAndAddsThemToTheirRoles()
    {
        var script = ExternalUserProvisioner.Script([
            new ExternalPrincipal("api-identity", CustodySchema.AppRole),
            new ExternalPrincipal("worker-identity", CustodySchema.AppRole),
            new ExternalPrincipal("verifier-identity", CustodySchema.VerifierRole),
        ]);

        const string expected = """
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            IF DATABASE_PRINCIPAL_ID(N'custody_app') IS NULL
                THROW 51001, N'Role missing: apply the migrations before provisioning users.', 1;
            IF DATABASE_PRINCIPAL_ID(N'custody_verifier') IS NULL
                THROW 51001, N'Role missing: apply the migrations before provisioning users.', 1;
            IF DATABASE_PRINCIPAL_ID(N'api-identity') IS NULL
                CREATE USER [api-identity] FROM EXTERNAL PROVIDER WITH DEFAULT_SCHEMA = dbo;
            IF IS_ROLEMEMBER(N'custody_app', N'api-identity') = 0
                ALTER ROLE [custody_app] ADD MEMBER [api-identity];
            IF DATABASE_PRINCIPAL_ID(N'worker-identity') IS NULL
                CREATE USER [worker-identity] FROM EXTERNAL PROVIDER WITH DEFAULT_SCHEMA = dbo;
            IF IS_ROLEMEMBER(N'custody_app', N'worker-identity') = 0
                ALTER ROLE [custody_app] ADD MEMBER [worker-identity];
            IF DATABASE_PRINCIPAL_ID(N'verifier-identity') IS NULL
                CREATE USER [verifier-identity] FROM EXTERNAL PROVIDER WITH DEFAULT_SCHEMA = dbo;
            IF IS_ROLEMEMBER(N'custody_verifier', N'verifier-identity') = 0
                ALTER ROLE [custody_verifier] ADD MEMBER [verifier-identity];

            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), script);
        Assert.DoesNotContain("PASSWORD", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LOGIN", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("db_owner", script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheScriptChecksOnlyTheRolesItUses()
    {
        var script = ExternalUserProvisioner.Script([
            new ExternalPrincipal("api-identity", CustodySchema.AppRole),
        ]);
        Assert.Contains("DATABASE_PRINCIPAL_ID(N'custody_app')", script, StringComparison.Ordinal);
        Assert.DoesNotContain("custody_verifier", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("api]; DROP TABLE ledger; --", CustodySchema.AppRole)]
    [InlineData("api'identity", CustodySchema.AppRole)]
    [InlineData("-api", CustodySchema.AppRole)]
    [InlineData("", CustodySchema.AppRole)]
    [InlineData("api-identity", "db_owner")]
    public void TheScriptRejectsUnsafeNamesAndOtherRoles(string name, string role) =>
        Assert.Throws<ArgumentException>(() =>
            ExternalUserProvisioner.Script([new ExternalPrincipal(name, role)])
        );

    [Fact]
    public void TheScriptRejectsNoPrincipalsAndDuplicates()
    {
        Assert.Throws<ArgumentException>(() => ExternalUserProvisioner.Script([]));
        Assert.Throws<ArgumentException>(() =>
            ExternalUserProvisioner.Script([
                new ExternalPrincipal("api-identity", CustodySchema.AppRole),
                new ExternalPrincipal("API-identity", CustodySchema.VerifierRole),
            ])
        );
    }
}
