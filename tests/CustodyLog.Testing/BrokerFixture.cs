using System.Text;
using DotNet.Testcontainers.Builders;
using Testcontainers.ServiceBus;
using Xunit;

namespace CustodyLog.Testing;

/// <summary>
/// The message broker emulator, backed by the <see cref="DatabaseFixture"/> database container over their
/// shared Docker network (no second database container). Use as a class or collection fixture next to the
/// <see cref="DatabaseFixture"/> assembly fixture. Host ports are random; the container is removed on dispose.
/// </summary>
public sealed class BrokerFixture : IAsyncLifetime
{
    /// <summary>Queue for scheduled handover expiry messages.</summary>
    public const string ExpiryQueue = "handover-expiry";

    /// <summary>Extra queues with the same properties, one per test (see <see cref="RentQueue"/>).</summary>
    public const int TestQueueCount = 8;

    // Same properties as the AppHost queue. The emulator allows at most PT5M for the duplicate-detection
    // window (spike 4).
    private const string QueueProperties = """
        {"DeadLetteringOnMessageExpiration":false,"DefaultMessageTimeToLive":"PT1H","DuplicateDetectionHistoryTimeWindow":"PT5M","ForwardDeadLetteredMessagesTo":"","ForwardTo":"","LockDuration":"PT1M","MaxDeliveryCount":10,"RequiresDuplicateDetection":true,"RequiresSession":false}
        """;

    private readonly ServiceBusContainer _container;
    private int _rented;

    public BrokerFixture(DatabaseFixture database)
    {
        ArgumentNullException.ThrowIfNull(database);
        var builder = new ServiceBusBuilder(ContainerImages.Broker);
        if (ContainerLog.Logger is { } logger)
        {
            builder = builder.WithLogger(logger);
        }

        _container = builder
            .WithAcceptLicenseAgreement(true)
            .WithMsSqlContainer(
                database.Network,
                database.Container,
                DatabaseFixture.NetworkAlias,
                database.SaPassword
            )
            .WithResourceMapping(
                Encoding.UTF8.GetBytes(EmulatorConfig()),
                FilePath.Of("/ServiceBus_Emulator/ConfigFiles/Config.json")
            )
            .Build();
    }

    /// <summary>Connection string for the Service Bus client (emulator mode).</summary>
    public string ConnectionString => _container.GetConnectionString();

    /// <summary>
    /// A queue no other test in this run uses, so messages of one test never reach another test's consumer.
    /// </summary>
    /// <exception cref="InvalidOperationException">All <see cref="TestQueueCount"/> queues are taken.</exception>
    public string RentQueue()
    {
        var next = Interlocked.Increment(ref _rented);
        return next <= TestQueueCount
            ? QueueName(next)
            : throw new InvalidOperationException(
                $"Only {TestQueueCount} test queues; raise BrokerFixture.TestQueueCount."
            );
    }

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    private static string QueueName(int index) =>
        index == 0 ? ExpiryQueue : ExpiryQueue + "-" + index;

    private static string EmulatorConfig()
    {
        var queues = string.Join(
            ",",
            Enumerable
                .Range(0, TestQueueCount + 1)
                .Select(i =>
                    "{\"Name\":\"" + QueueName(i) + "\",\"Properties\":" + QueueProperties + "}"
                )
        );
        return "{\"UserConfig\":{\"Namespaces\":[{\"Name\":\"sbemulatorns\",\"Queues\":["
            + queues
            + "],\"Topics\":[]}],\"Logging\":{\"Type\":\"File\"}}}";
    }
}
