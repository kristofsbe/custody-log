using CustodyLog.Adapters.Signing;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Provisioning;
using Microsoft.EntityFrameworkCore;

// Local development only (started once by the AppHost). Never prints connection strings or passwords.
// Environment:
//   ConnectionStrings__custody     owner connection to the custody database (migrations, logins)
//   PROVISION_APP_LOGIN / PROVISION_APP_PASSWORD
//   PROVISION_VERIFIER_LOGIN / PROVISION_VERIFIER_PASSWORD
//   PROVISION_KEY_DIR              optional: create the local signing key pair here when missing

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"{name} is not set.");

using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var ct = cancellation.Token;
var owner = Required("ConnectionStrings__custody");

await using (
    var db = new CustodyDbContext(
        new DbContextOptionsBuilder<CustodyDbContext>()
            .UseSqlServer(owner, sql => sql.EnableRetryOnFailure())
            .Options
    )
)
{
    await db.Database.MigrateAsync(ct);
}

Console.WriteLine("migrations applied");

await LoginProvisioner.ProvisionAsync(
    owner,
    new DatabaseLogin(Required("PROVISION_APP_LOGIN"), Required("PROVISION_APP_PASSWORD")),
    new DatabaseLogin(
        Required("PROVISION_VERIFIER_LOGIN"),
        Required("PROVISION_VERIFIER_PASSWORD")
    ),
    ct
);
Console.WriteLine("app and verifier logins provisioned");

if (Environment.GetEnvironmentVariable("PROVISION_KEY_DIR") is { Length: > 0 } keyDir)
{
    var privateKey = Path.Combine(keyDir, KeyIds.LocalDefault + KeyIds.PrivateKeySuffix);
    if (File.Exists(privateKey))
    {
        Console.WriteLine($"signing key {KeyIds.LocalDefault} already exists");
    }
    else
    {
        var paths = await LocalKeyFiles.GenerateAsync(keyDir, KeyIds.LocalDefault, ct);
        Console.WriteLine($"signing key pair created: {paths.PublicKeyPath}");
    }
}
