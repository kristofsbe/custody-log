using Aspire.Hosting.ApplicationModel;

// Local development: database, broker emulator (backed by the same database server), blob emulator, a
// one-shot provisioner, the API and the worker. Images are pinned by tag and digest (docs/decisions.md);
// every host port is assigned by Aspire.
var builder = DistributedApplication.CreateBuilder(args);

// `aspire publish` / `aspire deploy`: the Azure model with managed identities (AzurePublish.cs).
if (builder.ExecutionContext.IsPublishMode)
{
    AzurePublish.Configure(builder);
    await builder.Build().RunAsync();
    return;
}

const string AppLogin = "custody_app_login";
const string VerifierLogin = "custody_verifier_login";
const string Database = "custody";
var keyDir = Path.Combine(builder.AppHostDirectory, ".keys");

var sql = builder
    .AddSqlServer("sql")
    .WithImageTag("2022-CU28-GDR1-ubuntu-22.04")
    .WithImageSHA256("aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff");
var custody = sql.AddDatabase(Database);

var messaging = builder
    .AddAzureServiceBus("messaging")
    .RunAsEmulator(emulator =>
        emulator
            .WithImageTag("2.0.1")
            .WithImageSHA256("5a96d893b245031740f7d46e0fe5ff282d24b78c4b7d761dd57590f3f010a9b3")
            .WithSqlServer(sql)
    );
messaging
    .AddServiceBusQueue("handover-expiry")
    .WithProperties(queue =>
    {
        queue.RequiresDuplicateDetection = true;
        // The emulator refuses to start with more than 5 minutes.
        queue.DuplicateDetectionHistoryTimeWindow = TimeSpan.FromMinutes(5);
        queue.MaxDeliveryCount = 10;
        queue.LockDuration = TimeSpan.FromMinutes(1);
    });

var storage = builder
    .AddAzureStorage("storage")
    .RunAsEmulator(azurite =>
        azurite
            .WithImageTag("3.38.0")
            .WithImageSHA256("c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec")
    );
var checkpoints = storage.AddBlobContainer("checkpoints");

// Login passwords: generated once and persisted by Aspire (~/.aspire/secrets/custody-log-apphost/), never in the repo.
var passwordRule = new GenerateParameterDefault
{
    MinLength = 32,
    Special = false,
    MinLower = 1,
    MinUpper = 1,
    MinNumeric = 1,
};
var appPassword = builder.AddParameter(
    "app-login-password",
    passwordRule,
    secret: true,
    persist: true
);
var verifierPassword = builder.AddParameter(
    "verifier-login-password",
    passwordRule,
    secret: true,
    persist: true
);

var provisioner = builder
    .AddDotnetProject("provisioner", "../CustodyLog.Provisioner/CustodyLog.Provisioner.csproj")
    .WithReference(custody)
    .WaitFor(custody)
    .WithEnvironment("PROVISION_APP_LOGIN", AppLogin)
    .WithEnvironment("PROVISION_APP_PASSWORD", appPassword)
    .WithEnvironment("PROVISION_VERIFIER_LOGIN", VerifierLogin)
    .WithEnvironment("PROVISION_VERIFIER_PASSWORD", verifierPassword)
    .WithEnvironment("PROVISION_KEY_DIR", keyDir);

// The API and the worker connect as the app login (role custody_app), never as the owner.
var appConnection = ReferenceExpression.Create(
    $"Server={sql.Resource.Host},{sql.Resource.Port};Initial Catalog={Database};User ID={AppLogin};Password={appPassword};TrustServerCertificate=true"
);

// The checkpoint job reads the head as the verifier login (SELECT on the ledger only).
var verifierConnection = ReferenceExpression.Create(
    $"Server={sql.Resource.Host},{sql.Resource.Port};Initial Catalog={Database};User ID={VerifierLogin};Password={verifierPassword};TrustServerCertificate=true"
);

builder
    .AddDotnetProject("api", "../CustodyLog.Api/CustodyLog.Api.csproj")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    // Development loads the API's user secrets and appsettings.Development.json: the `dotnet user-jwts`
    // signing key, issuer and audience. Local runs only; publish mode returned above.
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("ConnectionStrings__Custody", appConnection)
    .WithHttpHealthCheck("/health")
    .WaitForCompletion(provisioner);

builder
    .AddDotnetProject("worker", "../CustodyLog.Worker/CustodyLog.Worker.csproj")
    .WithEnvironment("ConnectionStrings__Custody", appConnection)
    .WithEnvironment("ConnectionStrings__Verifier", verifierConnection)
    .WithReference(messaging)
    .WithReference(checkpoints)
    .WithEnvironment("Worker__SigningKeyPath", Path.Combine(keyDir, "local-dev-1.key.pem"))
    .WithEnvironment("Worker__CheckpointIntervalSeconds", "30")
    .WaitFor(messaging)
    .WaitFor(checkpoints)
    .WaitForCompletion(provisioner);

await builder.Build().RunAsync();
