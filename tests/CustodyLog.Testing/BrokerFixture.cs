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

    // The emulator allows at most PT5M for the duplicate-detection window (spike 4).
    private const string EmulatorConfig = """
        {"UserConfig":{"Namespaces":[{"Name":"sbemulatorns","Queues":[{"Name":"handover-expiry","Properties":{"DeadLetteringOnMessageExpiration":false,"DefaultMessageTimeToLive":"PT1H","DuplicateDetectionHistoryTimeWindow":"PT5M","ForwardDeadLetteredMessagesTo":"","ForwardTo":"","LockDuration":"PT1M","MaxDeliveryCount":10,"RequiresDuplicateDetection":true,"RequiresSession":false}}],"Topics":[]}],"Logging":{"Type":"File"}}}
        """;

    private readonly ServiceBusContainer _container;

    public BrokerFixture(DatabaseFixture database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _container = new ServiceBusBuilder(ContainerImages.Broker)
            .WithAcceptLicenseAgreement(true)
            .WithMsSqlContainer(
                database.Network,
                database.Container,
                DatabaseFixture.NetworkAlias,
                database.SaPassword
            )
            .WithResourceMapping(
                Encoding.UTF8.GetBytes(EmulatorConfig),
                FilePath.Of("/ServiceBus_Emulator/ConfigFiles/Config.json")
            )
            .Build();
    }

    /// <summary>Connection string for the Service Bus client (emulator mode).</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
