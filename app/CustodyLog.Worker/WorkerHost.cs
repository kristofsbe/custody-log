using Azure.Messaging.ServiceBus;
using CustodyLog.Adapters.Blob;
using CustodyLog.Adapters.Broker;
using CustodyLog.Adapters.LedgerReader;
using CustodyLog.Adapters.Signing;
using CustodyLog.Adapters.Sql;
using CustodyLog.Core.Checkpoints;
using CustodyLog.ServiceDefaults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace CustodyLog.Worker;

/// <summary>Registers the worker's services from configuration (used by Program and by the tests).</summary>
internal static class WorkerHost
{
    /// <summary>
    /// Adds the service defaults, the expiry dispatcher and consumer and (when an interval and a signing key are
    /// configured) the checkpoint scheduler. Loads the signing key now, so a bad key stops the start.
    /// </summary>
    public static async Task ConfigureAsync(
        HostApplicationBuilder builder,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddServiceDefaults();
        var options = builder.Configuration.GetSection(WorkerOptions.Section).Get<WorkerOptions>()
            ?? new WorkerOptions();
        builder.Services.AddSingleton(Options.Create(options));
        builder.Services.AddSingleton(TimeProvider.System);

        var database = Required(builder.Configuration, WorkerOptions.DatabaseConnection);
        var broker = Required(builder.Configuration, WorkerOptions.BrokerConnection);
        Func<CustodyDbContext> createContext = () =>
            new CustodyDbContext(
                new DbContextOptionsBuilder<CustodyDbContext>()
                    .UseSqlServer(database)
                    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                    .Options
            );

        // Shared key locally (emulator), managed identity when the value is a namespace endpoint.
        builder.Services.AddSingleton(_ =>
            BrokerClients.Create(broker, () =>
                AzureCredentials.Create(options.ManagedIdentityClientId)
            )
        );
        builder.Services.AddSingleton<IExpiryScheduler>(services => new ExpiryScheduler(
            services.GetRequiredService<ServiceBusClient>().CreateSender(options.ExpiryQueue)
        ));
        builder.Services.AddSingleton(services => new ExpiryDispatcher(
            createContext,
            services.GetRequiredService<IExpiryScheduler>(),
            services.GetRequiredService<ILogger<ExpiryDispatcher>>()
        ));
        builder.Services.AddHostedService(services => new DispatcherService(
            services.GetRequiredService<ExpiryDispatcher>(),
            TimeSpan.FromSeconds(Math.Max(1, options.DispatchIntervalSeconds)),
            Math.Max(1, options.DispatchBatchSize),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<DispatcherService>>()
        ));

        builder.Services.AddSingleton(services => new ExpiryHandler(
            createContext,
            services.GetRequiredService<ILogger<ExpiryHandler>>()
        ));
        builder.Services.AddSingleton(services =>
        {
            var logger = services.GetRequiredService<ILogger<ExpiryConsumer>>();
            // No observer in production; tests and proof scenarios register one to read outcomes per message id.
            var observers = services.GetServices<IExpiryOutcomeObserver>().ToArray();
            return new ExpiryConsumer(
                services.GetRequiredService<ServiceBusClient>(),
                options.ExpiryQueue,
                services.GetRequiredService<ExpiryHandler>().HandleAsync,
                services.GetRequiredService<TimeProvider>(),
                error =>
                {
                    WorkerLog.ConsumerError(logger, error);
                    return Task.CompletedTask;
                },
                onHandled: handled =>
                {
                    WorkerLog.MessageHandled(
                        logger,
                        handled.MessageId,
                        handled.HandoverId,
                        handled.Outcome
                    );
                    foreach (var observer in observers)
                    {
                        observer.OnHandled(handled);
                    }
                }
            );
        });
        builder.Services.AddHostedService(services => new ExpiryConsumerService(
            services.GetRequiredService<ExpiryConsumer>()
        ));

        if (options.RecoveryIntervalSeconds > 0)
        {
            builder.Services.AddSingleton(services => new ExpiryRecovery(
                createContext,
                services.GetRequiredService<IExpiryScheduler>(),
                TimeSpan.FromSeconds(Math.Max(1, options.RecoveryGraceSeconds)),
                TimeSpan.FromSeconds(Math.Max(1, options.RecoveryMaxBackoffSeconds)),
                services.GetRequiredService<ILogger<ExpiryRecovery>>()
            ));
            builder.Services.AddHostedService(services => new RecoveryService(
                services.GetRequiredService<ExpiryRecovery>(),
                TimeSpan.FromSeconds(options.RecoveryIntervalSeconds),
                Math.Max(1, options.RecoveryBatchSize),
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<ILogger<RecoveryService>>()
            ));
        }

        builder
            .Services.AddHealthChecks()
            .AddCheck(
                "database",
                new DelegateHealthCheck(async ct =>
                {
                    await using var db = createContext();
                    return await db.Database.CanConnectAsync(ct);
                })
            );

        if (options.CheckpointIntervalSeconds > 0)
        {
            await AddCheckpointSchedulerAsync(
                builder,
                options,
                builder.Configuration.GetConnectionString(WorkerOptions.VerifierConnection)
                    is { Length: > 0 } verifier
                    ? verifier
                    : database,
                cancellationToken
            );
        }
    }

    private static async Task AddCheckpointSchedulerAsync(
        HostApplicationBuilder builder,
        WorkerOptions options,
        string ledgerReadConnection,
        CancellationToken cancellationToken
    )
    {
        var signer = await LoadSignerAsync(options, cancellationToken);
        var trusted = await LoadTrustedKeysAsync(options, signer, cancellationToken);
        var store = new BlobCheckpointStore(
            CheckpointContainers.Create(
                Required(builder.Configuration, WorkerOptions.CheckpointsConnection),
                options.CheckpointContainer,
                () => AzureCredentials.Create(options.ManagedIdentityClientId)
            )
        );
        if (options.CreateCheckpointContainer)
        {
            await store.CreateContainerIfNotExistsAsync(cancellationToken);
        }

        builder.Services.AddSingleton(signer);
        builder.Services.AddSingleton(trusted);
        builder.Services.AddHostedService(services =>
        {
            var reader = new LedgerSnapshotReader(ledgerReadConnection);
            var job = new CheckpointJob(
                reader.ReadAllAsync,
                store,
                trusted,
                signer,
                services.GetRequiredService<TimeProvider>()
            );
            return new CheckpointScheduler(
                job,
                TimeSpan.FromSeconds(options.CheckpointIntervalSeconds),
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<ILogger<CheckpointScheduler>>()
            );
        });
    }

    private static async Task<IChainSigner> LoadSignerAsync(
        WorkerOptions options,
        CancellationToken cancellationToken
    )
    {
        if (options.SigningKeyUri is { } keyUri)
        {
            return ManagedKeyChainSigner.Create(
                keyUri,
                options.SigningKeyId
                    ?? throw new InvalidOperationException(
                        "Worker:SigningKeyUri needs Worker:SigningKeyId."
                    ),
                options.ManagedIdentityClientId
            );
        }

        if (options.SigningVaultUri is { } vaultUri)
        {
            var keyName = options.SigningKeyName
                ?? throw new InvalidOperationException(
                    "Worker:SigningVaultUri needs Worker:SigningKeyName."
                );
            return ManagedKeyChainSigner.Create(
                ManagedKeyChainSigner.KeyUri(vaultUri, keyName, options.SigningKeyVersion),
                options.SigningKeyId ?? keyName,
                options.ManagedIdentityClientId
            );
        }

        var path = options.SigningKeyPath
            ?? throw new InvalidOperationException(
                "The checkpoint scheduler needs Worker:SigningKeyPath, Worker:SigningKeyUri or Worker:SigningVaultUri (or Worker:CheckpointIntervalSeconds = 0)."
            );
        var keyId = options.SigningKeyId
            ?? KeyIds.FromFileName(path)
            ?? throw new InvalidOperationException(
                "Worker:SigningKeyId is required when the key file name is not a key id."
            );
        return await LocalEcdsaSigner.FromPemFileAsync(path, keyId, cancellationToken);
    }

    /// <summary>
    /// The keys the checkpoint job verifies with: <c>Worker:TrustedPublicKeyPaths</c>,
    /// <c>Worker:TrustedPublicKeys</c> and the public key of a local signing key. A bad or missing key stops the start.
    /// </summary>
    private static async Task<Es256SignatureVerifier> LoadTrustedKeysAsync(
        WorkerOptions options,
        IChainSigner signer,
        CancellationToken cancellationToken
    )
    {
        var configured = new List<TrustedKey>();
        foreach (var path in options.TrustedPublicKeyPaths)
        {
            var keyId = KeyIds.FromFileName(path)
                ?? throw new InvalidOperationException(
                    $"Worker:TrustedPublicKeyPaths: the file name '{Path.GetFileName(path)}' is not <keyId>.pub.pem."
                );
            configured.Add(
                new TrustedKey(keyId, await File.ReadAllTextAsync(path, cancellationToken))
            );
        }

        configured.AddRange(options.TrustedPublicKeys.Select(k => new TrustedKey(k.Key, k.Value)));

        try
        {
            return TrustedKeys.ForCheckpointJob(signer, configured);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                "The checkpoint scheduler needs the trusted public keys (Worker:TrustedPublicKeyPaths or Worker:TrustedPublicKeys): "
                    + ex.Message,
                ex
            );
        }
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Connection string '{name}' is not configured.");

    private sealed class DelegateHealthCheck(Func<CancellationToken, Task<bool>> check)
        : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context,
            CancellationToken cancellationToken = default
        ) =>
            await check(cancellationToken)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy();
    }
}

/// <summary>Log messages shared by the worker setup.</summary>
internal static partial class WorkerLog
{
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Expiry consumer error; the broker redelivers the message"
    )]
    public static partial void ConsumerError(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Expiry message {MessageId} for handover {HandoverId}: {Outcome}"
    )]
    public static partial void MessageHandled(
        ILogger logger,
        string messageId,
        Guid handoverId,
        ExpiryOutcomeKind outcome
    );
}
