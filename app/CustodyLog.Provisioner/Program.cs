using CustodyLog.Adapters.Signing;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Provisioning;
using Microsoft.EntityFrameworkCore;

// One-shot provisioning. Never prints connection strings or passwords.
// PROVISION_MODE selects what it does with the principals (default `logins`):
//   logins   local development (started once by the AppHost): migrations, SQL logins with passwords.
//   external Azure SQL: migrations, then contained users FROM EXTERNAL PROVIDER for managed identities.
//   script   print the external-mode user script and exit; connects to nothing.
// Environment:
//   ConnectionStrings__custody     owner connection to the custody database (logins and external modes)
//   PROVISION_APP_LOGIN / PROVISION_APP_PASSWORD             (logins mode)
//   PROVISION_VERIFIER_LOGIN / PROVISION_VERIFIER_PASSWORD   (logins mode)
//   PROVISION_APP_PRINCIPALS       comma-separated identity names for custody_app (external and script modes)
//   PROVISION_VERIFIER_PRINCIPALS  comma-separated identity names for custody_verifier (optional)
//   PROVISION_KEY_DIR              optional (logins mode): create the local signing key pair here when missing

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"{name} is not set.");

static IEnumerable<ExternalPrincipal> Principals(string variable, string role) =>
    (Environment.GetEnvironmentVariable(variable) ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(name => new ExternalPrincipal(name, role));

var mode = Environment.GetEnvironmentVariable("PROVISION_MODE") is { Length: > 0 } m ? m : "logins";
if (mode is not ("logins" or "external" or "script"))
{
    throw new InvalidOperationException("PROVISION_MODE must be logins, external or script.");
}

List<ExternalPrincipal> external =
    mode == "logins"
        ? []
        :
        [
            .. Principals("PROVISION_APP_PRINCIPALS", CustodySchema.AppRole),
            .. Principals("PROVISION_VERIFIER_PRINCIPALS", CustodySchema.VerifierRole),
        ];

if (mode == "script")
{
    Console.Write(ExternalUserProvisioner.Script(external));
    return;
}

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

if (mode == "external")
{
    await ExternalUserProvisioner.ProvisionAsync(owner, external, ct);
    Console.WriteLine($"{external.Count} managed identity users provisioned");
    return;
}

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
