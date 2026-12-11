using System.Diagnostics;
using Azure.Storage.Blobs;
using CustodyLog.Adapters.Broker;
using CustodyLog.Testing;
using CustodyLog.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>Which parts of the stack a scenario needs and how the worker runs.</summary>
/// <param name="CheckpointIntervalSeconds">Worker checkpoint interval; 0 turns the checkpoint scheduler off.</param>
/// <param name="StartWorker">Start the worker with the stack (otherwise call <see cref="CustodyStack.StartWorkerAsync"/>).</param>
/// <param name="CaptureSpans">Keep the API's spans in memory (<see cref="ApiHost.Spans"/>).</param>
internal sealed record StackOptions(
    int CheckpointIntervalSeconds = 2,
    bool StartWorker = true,
    bool CaptureSpans = false
);

/// <summary>
/// The real stack of one scenario run: a database server, the message broker emulator (backed by that server)
/// and the blob emulator from the test fixtures (images pinned by digest, random host ports, random passwords,
/// unique network and container names), one migrated database with the app and verifier logins, a local
/// signing key pair made with <c>custody keygen</c>, the API (Kestrel on a random loopback port) and the worker
/// host with the same wiring as their Program. Everything is registered for cleanup on the scenario context,
/// so a failing teardown fails the run.
/// </summary>
internal sealed class CustodyStack
{
    public const string Container = "checkpoints";

    private IHost? _worker;

    private CustodyStack(
        DatabaseFixture server,
        BrokerFixture broker,
        BlobStoreFixture blobs,
        CustodyDatabase database,
        string keyDirectory,
        ApiHost api
    )
    {
        Server = server;
        Broker = broker;
        Blobs = blobs;
        Database = database;
        KeyDirectory = keyDirectory;
        Api = api;
    }

    public DatabaseFixture Server { get; }

    public BrokerFixture Broker { get; }

    public BlobStoreFixture Blobs { get; }

    public CustodyDatabase Database { get; }

    public string KeyDirectory { get; }

    public ApiHost Api { get; }

    public string PublicKeyPath => Path.Combine(KeyDirectory, "local-dev-1.pub.pem");

    public string PrivateKeyPath => Path.Combine(KeyDirectory, "local-dev-1.key.pem");

    /// <summary>Outcome of every expiry message the worker completed (any worker started by this stack).</summary>
    public ExpiryOutcomeRecorder ExpiryOutcomes { get; } = new();

    public BlobContainerClient Checkpoints => new(Blobs.ConnectionString, Container);

    /// <summary>The <c>custody</c> CLI with this stack's verifier login, blob container and public key.</summary>
    public CustodyCli Cli =>
        new(
            new Dictionary<string, string>
            {
                ["CUSTODY_SQL"] = Database.VerifierConnectionString,
                ["CUSTODY_BLOB"] = Blobs.ConnectionString,
                ["CUSTODY_CONTAINER"] = Container,
                ["CUSTODY_PUBLIC_KEY"] = PublicKeyPath,
                ["CUSTODY_PRIVATE_KEY"] = PrivateKeyPath,
            }
        );

    public static async Task<CustodyStack> StartAsync(
        ScenarioContext context,
        StackOptions options,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var started = Stopwatch.StartNew();
        Terminal.Step("Start the stack");
        Terminal.Note(
            "database server, message broker emulator and blob emulator in containers (pinned by digest, random ports)"
        );
        ContainerLog.Logger = new FileLogger(
            Path.Combine(context.OutputDirectory, "containers.log")
        );
        context.RecordImage("database", ContainerImages.Database);
        context.RecordImage("broker", ContainerImages.Broker);
        context.RecordImage("blob-store", ContainerImages.BlobStore);

        var server = new DatabaseFixture();
        context.RegisterCleanup(server.DisposeAsync);
        var blobs = new BlobStoreFixture();
        context.RegisterCleanup(blobs.DisposeAsync);
        await Task.WhenAll(server.InitializeAsync().AsTask(), blobs.InitializeAsync().AsTask());

        var broker = new BrokerFixture(server);
        context.RegisterCleanup(broker.DisposeAsync);
        var brokerStart = broker.InitializeAsync().AsTask();

        var database = await server.CreateDatabaseAsync(cancellationToken);
        await new BlobContainerClient(blobs.ConnectionString, Container).CreateIfNotExistsAsync(
            cancellationToken: cancellationToken
        );

        var keyDirectory = Path.Combine(Path.GetTempPath(), "custody-proof-" + Secrets.NewSuffix());
        context.RegisterCleanup(() =>
        {
            if (Directory.Exists(keyDirectory))
            {
                Directory.Delete(keyDirectory, recursive: true);
            }

            return ValueTask.CompletedTask;
        });

        await brokerStart;
        Terminal.Good(
            $"containers up in {started.Elapsed.TotalSeconds:F0} s; database migrated, app and verifier logins created"
        );

        var keygen = await new CustodyCli(new Dictionary<string, string>()).RunAsync(
            ["keygen", "--out", keyDirectory],
            "custody keygen --out $KEYS",
            cancellationToken
        );
        if (keygen.ExitCode != 0)
        {
            throw new InvalidOperationException($"custody keygen exited {keygen.ExitCode}");
        }

        Terminal.Note(
            "the private key signs checkpoints; custody verify trusts only the public key"
        );

        var api = new ApiHost(database.AppConnectionString, options.CaptureSpans);
        context.RegisterCleanup(api.DisposeAsync);
        api.Start();
        Terminal.Good("API listening on a random loopback port (app login: append only)");

        var stack = new CustodyStack(server, broker, blobs, database, keyDirectory, api);
        context.RegisterCleanup(stack.StopWorkerAsync);
        if (options.StartWorker)
        {
            await stack.StartWorkerAsync(options.CheckpointIntervalSeconds, cancellationToken);
        }

        return stack;
    }

    /// <summary>Starts the worker host: expiry dispatcher and consumer, and the checkpoint scheduler.</summary>
    public async Task StartWorkerAsync(
        int checkpointIntervalSeconds,
        CancellationToken cancellationToken
    )
    {
        if (_worker is not null)
        {
            throw new InvalidOperationException("The worker is already running.");
        }

        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings
            {
                EnvironmentName = "Proof",
                Args = [],
                ContentRootPath = AppContext.BaseDirectory,
            }
        );
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Warning",
                ["ConnectionStrings:Custody"] = Database.AppConnectionString,
                ["ConnectionStrings:Verifier"] = Database.VerifierConnectionString,
                ["ConnectionStrings:messaging"] = Broker.ConnectionString,
                ["ConnectionStrings:checkpoints"] =
                    $"{Blobs.ConnectionString};ContainerName={Container}",
                ["Worker:ExpiryQueue"] = BrokerFixture.ExpiryQueue,
                ["Worker:DispatchIntervalSeconds"] = "1",
                ["Worker:CheckpointIntervalSeconds"] = checkpointIntervalSeconds.ToString(
                    System.Globalization.CultureInfo.InvariantCulture
                ),
                ["Worker:SigningKeyPath"] = PrivateKeyPath,
            }
        );
        await WorkerHost.ConfigureAsync(builder, cancellationToken);
        // Proof only: records the outcome of every completed expiry message, per message id.
        builder.Services.AddSingleton<IExpiryOutcomeObserver>(ExpiryOutcomes);
        var host = builder.Build();
        await host.StartAsync(cancellationToken);
        _worker = host;
        Terminal.Good(
            checkpointIntervalSeconds > 0
                ? $"worker running: expiry dispatcher and consumer, checkpoint job every {checkpointIntervalSeconds} s (local signing key)"
                : "worker running: expiry dispatcher and consumer"
        );
    }

    /// <summary>Stops the worker host (no-op when it is not running).</summary>
    public async ValueTask StopWorkerAsync()
    {
        if (_worker is not { } host)
        {
            return;
        }

        _worker = null;
        await host.StopAsync(CancellationToken.None);
        host.Dispose();
    }
}
