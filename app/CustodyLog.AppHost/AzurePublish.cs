using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.KeyVault;
using Azure.Provisioning.ServiceBus;
using Azure.Provisioning.Storage;

/// <summary>
/// The Azure model used by <c>aspire publish</c> and <c>aspire deploy</c> (publish mode only; a local run
/// never reaches this). Every process signs in with its own user-assigned managed identity; nothing holds a
/// key or a password. See docs/deploy.md and docs/decisions.md ("Managed identity deploy path").
/// </summary>
internal static class AzurePublish
{
    private const string Database = "custody";
    private const string CheckpointKeyName = "checkpoint-1";

    public static void Configure(IDistributedApplicationBuilder builder)
    {
        builder.AddAzureContainerAppEnvironment("env");

        var apiIdentity = builder.AddAzureUserAssignedIdentity("api-identity");
        var workerIdentity = builder.AddAzureUserAssignedIdentity("worker-identity");
        // For a scheduled or manual verification run: reads checkpoints and the ledger, writes nothing.
        var verifierIdentity = builder.AddAzureUserAssignedIdentity("verifier-identity");
        var provisionerIdentity = builder.AddAzureUserAssignedIdentity("provisioner-identity");

        var sql = builder.AddAzureSqlServer("sql");
        var custody = sql.AddDatabase(Database);
        // Aspire adds every identity that references the server to db_owner (a deployment script). Only
        // the provisioner keeps that grant; the API and the worker get custody_app from the provisioner.
        var ownerRoles = sql
            .Resource.Annotations.OfType<DefaultRoleAssignmentsAnnotation>()
            .Single()
            .Roles;
        sql.ClearDefaultRoleAssignments();

        var messaging = builder.AddAzureServiceBus("messaging");
        messaging
            .AddServiceBusQueue("handover-expiry")
            .WithProperties(queue =>
            {
                queue.RequiresDuplicateDetection = true;
                queue.DuplicateDetectionHistoryTimeWindow = TimeSpan.FromMinutes(5);
                queue.MaxDeliveryCount = 10;
                queue.LockDuration = TimeSpan.FromMinutes(1);
            });

        var storage = builder
            .AddAzureStorage("storage")
            .ConfigureInfrastructure(infra =>
            {
                var account = infra.GetProvisionableResources().OfType<StorageAccount>().Single();
                infra.Add(
                    account.CreateRoleAssignment(
                        StorageBuiltInRole.StorageBlobDataReader,
                        RoleManagementPrincipalType.ServicePrincipal,
                        verifierIdentity.Resource.PrincipalId.AsProvisioningParameter(
                            infra,
                            "verifierPrincipalId"
                        ),
                        "verifier"
                    )
                );
            });
        var checkpoints = storage.AddBlobContainer("checkpoints");

        var vault = builder
            .AddAzureKeyVault("vault")
            .ConfigureInfrastructure(infra =>
            {
                var service = infra.GetProvisionableResources().OfType<KeyVaultService>().Single();
                // Demo vault: soft delete stays on (it cannot be turned off), purge protection stays off so
                // teardown can purge the vault. Production enables purge protection.
                service.Properties.SoftDeleteRetentionInDays = 7;
                var key = new CheckpointKey("checkpointKey")
                {
                    Parent = service,
                    Name = CheckpointKeyName,
                    KeyType = "EC",
                    CurveName = "P-256",
                    Exportable = false,
                };
                key.KeyOperations.Add("sign");
                key.KeyOperations.Add("verify");
                infra.Add(key);
            });

        // The public key of the vault key, filled in after the first deploy (docs/deploy.md). The worker
        // verifies the ledger and the existing checkpoints with it before it signs.
        var checkpointPublicKey = builder.AddParameter("checkpoint-public-key", secret: false);

        // Directory sign-in as the process's own identity. No WithReference to the database: Aspire would
        // add every referencing identity to db_owner. The provisioner adds the identities to custody_app
        // and custody_verifier instead.
        var appConnection = ReferenceExpression.Create(
            $"Server=tcp:{sql.Resource.FullyQualifiedDomainName},1433;Encrypt=True;Authentication=\"Active Directory Default\";Database={Database}"
        );

        // One-shot job: migrations, then contained users for the identities. The only resource with a
        // database reference, so the only owner.
        var provisioner = builder
            .AddDotnetProject(
                "provisioner",
                "../CustodyLog.Provisioner/CustodyLog.Provisioner.csproj"
            )
            .WithAzureUserAssignedIdentity(provisionerIdentity)
            .WithReference(custody)
            .WithAnnotation(new RoleAssignmentAnnotation(sql.Resource, ownerRoles))
            .WithEnvironment("PROVISION_MODE", "external")
            .WithEnvironment(
                "PROVISION_APP_PRINCIPALS",
                ReferenceExpression.Create(
                    $"{apiIdentity.Resource.PrincipalName},{workerIdentity.Resource.PrincipalName}"
                )
            )
            .WithEnvironment(
                "PROVISION_VERIFIER_PRINCIPALS",
                ReferenceExpression.Create($"{verifierIdentity.Resource.PrincipalName}")
            )
            .PublishAsAzureContainerAppJob();

        builder
            .AddDotnetProject("api", "../CustodyLog.Api/CustodyLog.Api.csproj")
            .WithAzureUserAssignedIdentity(apiIdentity)
            .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
            .WithExternalHttpEndpoints()
            .WithEnvironment("ConnectionStrings__Custody", appConnection)
            .WithHttpHealthCheck("/health")
            .WaitForCompletion(provisioner);

        builder
            .AddDotnetProject("worker", "../CustodyLog.Worker/CustodyLog.Worker.csproj")
            .WithAzureUserAssignedIdentity(workerIdentity)
            .WithEnvironment("ConnectionStrings__Custody", appConnection)
            .WithReference(messaging)
            .WithReference(checkpoints)
            .WithRoleAssignments(
                messaging,
                ServiceBusBuiltInRole.AzureServiceBusDataSender,
                ServiceBusBuiltInRole.AzureServiceBusDataReceiver
            )
            .WithRoleAssignments(storage, StorageBuiltInRole.StorageBlobDataContributor)
            .WithRoleAssignments(vault, KeyVaultBuiltInRole.KeyVaultCryptoUser)
            .WithEnvironment("Worker__SigningVaultUri", vault.Resource.VaultUri)
            .WithEnvironment("Worker__SigningKeyName", CheckpointKeyName)
            .WithEnvironment($"Worker__TrustedPublicKeys__{CheckpointKeyName}", checkpointPublicKey)
            .WaitForCompletion(provisioner);
    }
}
